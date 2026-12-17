using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private readonly CatalogContext _context;
    private readonly IPaymentGateway _gateway;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPaymentGateway gateway,
        PayPalOptions options,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _gateway = gateway;
        _options = options;
        _logger = logger;
    }

    public async Task<CreateOrderResult> CreateOrderAsync(
        string buyerId,
        CreateOrderCommand command,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "Authenticated shopper identity is required.");
        }

        if (command.Items is null || command.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one catalog item is required.");
        }

        var grouped = new Dictionary<int, int>();
        foreach (var item in command.Items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "Catalog item ids must be positive.");
            }
            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "Quantities must be positive.");
            }
            grouped[item.CatalogItemId] = grouped.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var ids = grouped.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(i => ids.Contains(i.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(400, $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var (catalogItemId, quantity) in grouped)
        {
            var catalogItem = catalogItems.First(c => c.Id == catalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/eCatalog-item-default.png"
                : catalogItem.PictureUri;
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, quantity));
        }

        var shipping = command.ShippingAddress;
        var address = new Address(
            ValueOrDefault(shipping?.Street),
            ValueOrDefault(shipping?.City),
            ValueOrDefault(shipping?.State),
            ValueOrDefault(shipping?.Country),
            ValueOrDefault(shipping?.ZipCode));

        var order = new Order(buyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        var total = RoundMoney(order.Total());
        if (total <= 0)
        {
            throw new PaymentOperationException(400, "Order total must be positive.");
        }

        var payment = new OrderPayment(order.Id, buyerId, _options.Currency, total);
        _context.OrderPayments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created eShop order {OrderId} for buyer {BuyerId} total {Total} {Currency}",
            order.Id, buyerId, total, payment.Currency);

        return new CreateOrderResult
        {
            OrderId = order.Id,
            Total = payment.Amount,
            Currency = payment.Currency,
            PaymentState = order.PaymentState.ToString()
        };
    }

    public async Task<PaymentResult> PayAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken)
    {
        var (order, payment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }
        if (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (payment is null)
        {
            payment = new OrderPayment(order.Id, order.BuyerId, _options.Currency, RoundMoney(order.Total()));
            _context.OrderPayments.Add(payment);
            await _context.SaveChangesAsync(cancellationToken);
        }

        if (order.PaymentState is OrderPaymentState.Authorized
            or OrderPaymentState.Fulfilled
            or OrderPaymentState.PartiallyRefunded
            or OrderPaymentState.Refunded)
        {
            return BuildPaymentResult(order, payment);
        }
        if (order.PaymentState == OrderPaymentState.Cancelled)
        {
            throw new PaymentOperationException(409, "The order was cancelled and can no longer be paid.");
        }

        var hasCard = command.Card is not null;
        var hasSavedCard = command.PaymentMethodId.HasValue;
        if (hasCard == hasSavedCard)
        {
            throw new PaymentOperationException(400, "Provide either card details or a saved payment method id, but not both.");
        }

        PayPalCardDetails? cardDetails = null;
        string? vaultId = null;
        int? savedPaymentMethodId = null;
        string? fallbackBrand = null;
        string? fallbackLast4 = null;

        if (hasCard)
        {
            var normalized = NormalizeCard(command.Card!);
            cardDetails = normalized.Details;
            fallbackBrand = normalized.Brand;
            fallbackLast4 = normalized.Last4;
        }
        else
        {
            var method = await _context.SavedPaymentMethods.FirstOrDefaultAsync(
                m => m.Id == command.PaymentMethodId!.Value &&
                     m.BuyerId == buyerId &&
                     m.DeletedAt == null,
                cancellationToken);
            if (method is null)
            {
                throw new PaymentOperationException(404, "Saved payment method not found.");
            }

            vaultId = method.PayPalTokenId;
            savedPaymentMethodId = method.Id;
            fallbackBrand = method.Brand;
            fallbackLast4 = method.Last4;
        }

        var claimKey = $"pay:{orderId}";
        var claim = await TryAcquireClaimAsync(claimKey, "pay", orderId, cancellationToken);
        if (claim is null)
        {
            _context.ChangeTracker.Clear();
            var (freshOrder, freshPayment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
            if (freshOrder is not null && freshPayment is not null &&
                freshOrder.PaymentState is OrderPaymentState.Authorized
                    or OrderPaymentState.Fulfilled
                    or OrderPaymentState.PartiallyRefunded
                    or OrderPaymentState.Refunded)
            {
                return BuildPaymentResult(freshOrder, freshPayment);
            }
            var existingClaim = await _context.OperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == claimKey, cancellationToken);
            if (existingClaim?.Status == "Unknown")
            {
                throw new PaymentOperationException(409, "A previous payment attempt for this order has an unknown outcome. Check reconciliation before retrying.");
            }
            throw new PaymentOperationException(409, "Payment for this order is already in progress.");
        }

        try
        {
            // Re-read after claim to make sure state did not change while acquiring the claim.
            await _context.Entry(order).ReloadAsync(cancellationToken);
            await _context.Entry(payment).ReloadAsync(cancellationToken);
            if (order.PaymentState != OrderPaymentState.AwaitingPayment)
            {
                await ReleaseClaimAsync(claim);
                if (order.PaymentState is OrderPaymentState.Authorized
                    or OrderPaymentState.Fulfilled
                    or OrderPaymentState.PartiallyRefunded
                    or OrderPaymentState.Refunded)
                {
                    return BuildPaymentResult(order, payment);
                }
                throw new PaymentOperationException(409, "The order is no longer awaiting payment.");
            }

            var requestId = $"pay-{orderId}-{Guid.NewGuid():N}";
            var result = await _gateway.AuthorizeOrderAsync(
                orderId,
                payment.InvoiceId,
                payment.Amount,
                payment.Currency,
                cardDetails,
                vaultId,
                requestId,
                cancellationToken);

            if (result.RequiresPayerAction)
            {
                await ReleaseClaimAsync(claim);
                _logger.LogWarning(
                    "PayPal requires payer action for eShop order {OrderId}, PayPal order {PayPalOrderId}",
                    orderId, result.PayPalOrderId);
                throw new PaymentOperationException(
                    409,
                    "PayPal requires shopper approval in a browser to complete this card payment. Browser approval is not supported by this API.");
            }

            if (string.IsNullOrWhiteSpace(result.AuthorizationId))
            {
                await ReleaseClaimAsync(claim);
                throw new PaymentOperationException(502, "PayPal did not return an authorization identifier.");
            }

            payment.SetPayPalOrder(result.PayPalOrderId);
            payment.SetAuthorization(result.AuthorizationId, result.AuthorizationStatus, result.AuthorizationExpirationTime);
            payment.SetCard(result.CardBrand ?? fallbackBrand, result.CardLast4 ?? fallbackLast4, savedPaymentMethodId);
            order.MarkAuthorized();
            claim.Complete(result.AuthorizationId);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Authorized eShop order {OrderId} with PayPal authorization {AuthorizationId} status {Status}",
                orderId, result.AuthorizationId, result.AuthorizationStatus);

            return BuildPaymentResult(order, payment);
        }
        catch (PaymentOperationException ex)
        {
            if (ex.OutcomeUnknown)
            {
                await MarkClaimUnknownAsync(claim, cancellationToken);
            }
            else
            {
                await ReleaseClaimAsync(claim);
            }
            throw;
        }
        catch (Exception ex)
        {
            await MarkClaimUnknownAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error while paying order {OrderId}; outcome may be unknown.", orderId);
            throw new PaymentOperationException(502, "Payment outcome is unknown because of an unexpected error. Check the order before retrying.", ex, outcomeUnknown: true);
        }
    }

    public async Task<PaymentResult> FulfilAsync(int orderId, CancellationToken cancellationToken)
    {
        var (order, payment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }
        if (payment is null)
        {
            throw new PaymentOperationException(409, "Order has no payment record to fulfil.");
        }

        if (order.PaymentState is OrderPaymentState.Fulfilled
            or OrderPaymentState.PartiallyRefunded
            or OrderPaymentState.Refunded)
        {
            return BuildPaymentResult(order, payment);
        }
        if (order.PaymentState == OrderPaymentState.Cancelled)
        {
            throw new PaymentOperationException(409, "Order was cancelled and cannot be fulfilled.");
        }
        if (order.PaymentState == OrderPaymentState.AwaitingPayment)
        {
            throw new PaymentOperationException(409, "Order has not been paid/authorized yet.");
        }
        if (string.IsNullOrWhiteSpace(payment.AuthorizationId) || string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            throw new PaymentOperationException(409, "Order has no PayPal authorization to capture.");
        }

        var claimKey = $"fulfil:{orderId}";
        var claim = await TryAcquireClaimAsync(claimKey, "fulfil", orderId, cancellationToken);
        if (claim is null)
        {
            _context.ChangeTracker.Clear();
            var (freshOrder, freshPayment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
            if (freshOrder is not null && freshPayment is not null &&
                freshOrder.PaymentState is OrderPaymentState.Fulfilled
                    or OrderPaymentState.PartiallyRefunded
                    or OrderPaymentState.Refunded)
            {
                return BuildPaymentResult(freshOrder, freshPayment);
            }
            var existingClaim = await _context.OperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == claimKey, cancellationToken);
            if (existingClaim?.Status == "Unknown")
            {
                throw new PaymentOperationException(409, "A previous capture attempt for this order has an unknown outcome. Check reconciliation before retrying.");
            }
            throw new PaymentOperationException(409, "Fulfilment for this order is already in progress.");
        }

        var reauthorized = false;
        try
        {
            await _context.Entry(order).ReloadAsync(cancellationToken);
            await _context.Entry(payment).ReloadAsync(cancellationToken);
            if (order.PaymentState is OrderPaymentState.Fulfilled
                or OrderPaymentState.PartiallyRefunded
                or OrderPaymentState.Refunded)
            {
                await ReleaseClaimAsync(claim);
                return BuildPaymentResult(order, payment);
            }
            if (order.PaymentState != OrderPaymentState.Authorized)
            {
                await ReleaseClaimAsync(claim);
                throw new PaymentOperationException(409, "Order is not in an authorized state and cannot be fulfilled.");
            }

            if (IsAuthorizationStale(payment))
            {
                await RenewAuthorizationAsync(order, payment, cancellationToken);
                reauthorized = true;
            }

            PayPalCaptureResult capture;
            try
            {
                capture = await CaptureAsync(order, payment, cancellationToken);
            }
            catch (PaymentOperationException ex) when (ex.StaleAuthorization && !reauthorized)
            {
                await RenewAuthorizationAsync(order, payment, cancellationToken);
                reauthorized = true;
                try
                {
                    capture = await CaptureAsync(order, payment, cancellationToken);
                }
                catch (PaymentOperationException retryEx) when (retryEx.StaleAuthorization)
                {
                    await ReleaseClaimAsync(claim);
                    throw new PaymentOperationException(
                        409,
                        "The payment authorization has expired and can no longer be renewed. Cancel the order or have the shopper pay again.",
                        retryEx);
                }
            }

            if (string.IsNullOrWhiteSpace(capture.CaptureId))
            {
                await ReleaseClaimAsync(claim);
                throw new PaymentOperationException(502, "PayPal did not return a capture identifier.");
            }

            payment.SetCapture(
                capture.CaptureId,
                capture.Status,
                capture.CapturedAmount,
                capture.PayPalFee,
                capture.NetAmount);
            order.MarkFulfilled();
            claim.Complete(capture.CaptureId);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Fulfilled eShop order {OrderId} with PayPal capture {CaptureId} amount {Amount} fee {Fee} net {Net}",
                orderId, capture.CaptureId, capture.CapturedAmount, capture.PayPalFee, capture.NetAmount);

            return BuildPaymentResult(order, payment);
        }
        catch (PaymentOperationException ex)
        {
            if (ex.OutcomeUnknown)
            {
                await MarkClaimUnknownAsync(claim, cancellationToken);
            }
            else
            {
                await ReleaseClaimAsync(claim);
            }
            throw;
        }
        catch (Exception ex)
        {
            await MarkClaimUnknownAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error while fulfilling order {OrderId}; capture outcome may be unknown.", orderId);
            throw new PaymentOperationException(502, "Capture outcome is unknown because of an unexpected error. Check reconciliation before retrying.", ex, outcomeUnknown: true);
        }
    }

    public async Task<PaymentResult> CancelAsync(int orderId, CancellationToken cancellationToken)
    {
        var (order, payment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (order.PaymentState == OrderPaymentState.Cancelled)
        {
            return BuildPaymentResult(order, payment);
        }
        if (order.PaymentState is OrderPaymentState.Fulfilled
            or OrderPaymentState.PartiallyRefunded
            or OrderPaymentState.Refunded)
        {
            throw new PaymentOperationException(409, "Order has already been fulfilled and can no longer be cancelled.");
        }

        var claimKey = $"cancel:{orderId}";
        var claim = await TryAcquireClaimAsync(claimKey, "cancel", orderId, cancellationToken);
        if (claim is null)
        {
            _context.ChangeTracker.Clear();
            var (freshOrder, freshPayment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
            if (freshOrder is not null && freshOrder.PaymentState == OrderPaymentState.Cancelled)
            {
                return BuildPaymentResult(freshOrder, freshPayment);
            }
            var existingClaim = await _context.OperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == claimKey, cancellationToken);
            if (existingClaim?.Status == "Unknown")
            {
                throw new PaymentOperationException(409, "A previous cancellation attempt for this order has an unknown outcome. Check reconciliation before retrying.");
            }
            throw new PaymentOperationException(409, "Cancellation for this order is already in progress.");
        }

        try
        {
            await _context.Entry(order).ReloadAsync(cancellationToken);
            if (payment is not null)
            {
                await _context.Entry(payment).ReloadAsync(cancellationToken);
            }
            if (order.PaymentState == OrderPaymentState.Cancelled)
            {
                await ReleaseClaimAsync(claim);
                return BuildPaymentResult(order, payment);
            }
            if (order.PaymentState is OrderPaymentState.Fulfilled
                or OrderPaymentState.PartiallyRefunded
                or OrderPaymentState.Refunded)
            {
                await ReleaseClaimAsync(claim);
                throw new PaymentOperationException(409, "Order has already been fulfilled and can no longer be cancelled.");
            }

            if (order.PaymentState == OrderPaymentState.Authorized && payment is not null)
            {
                if (string.IsNullOrWhiteSpace(payment.AuthorizationId) || string.IsNullOrWhiteSpace(payment.PayPalOrderId))
                {
                    await ReleaseClaimAsync(claim);
                    throw new PaymentOperationException(409, "Order has no PayPal authorization to void.");
                }

                await _gateway.VoidAuthorizationAsync(
                    payment.PayPalOrderId,
                    payment.AuthorizationId,
                    $"void-{orderId}-{Guid.NewGuid():N}",
                    cancellationToken);
                payment.MarkAuthorizationVoided("VOIDED");
            }

            order.MarkCancelled();
            claim.Complete();
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Cancelled eShop order {OrderId}", orderId);
            return BuildPaymentResult(order, payment);
        }
        catch (PaymentOperationException ex)
        {
            if (ex.OutcomeUnknown)
            {
                await MarkClaimUnknownAsync(claim, cancellationToken);
            }
            else
            {
                await ReleaseClaimAsync(claim);
            }
            throw;
        }
        catch (Exception ex)
        {
            await MarkClaimUnknownAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error while cancelling order {OrderId}; outcome may be unknown.", orderId);
            throw new PaymentOperationException(502, "Cancellation outcome is unknown because of an unexpected error. Check reconciliation before retrying.", ex, outcomeUnknown: true);
        }
    }

    public async Task<RefundResult> RefundAsync(
        string buyerId,
        int orderId,
        RefundCommand command,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            throw new PaymentOperationException(400, "IdempotencyKey is required.");
        }

        var key = command.IdempotencyKey.Trim();
        if (key.Length > 255)
        {
            throw new PaymentOperationException(400, "IdempotencyKey must be 255 characters or fewer.");
        }

        var (order, payment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "Order not found.");
        }
        if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId) || string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            throw new PaymentOperationException(409, "Order has not been captured; refunds are only available after fulfilment.");
        }
        if (order.PaymentState is not (OrderPaymentState.Fulfilled or OrderPaymentState.PartiallyRefunded or OrderPaymentState.Refunded))
        {
            throw new PaymentOperationException(409, "Order has not been fulfilled; refunds are only available after capture.");
        }

        var existingRefund = await _context.RefundRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key, cancellationToken);
        if (existingRefund is not null)
        {
            if (!string.IsNullOrWhiteSpace(existingRefund.PayPalRefundId))
            {
                return new RefundResult
                {
                    RefundId = existingRefund.PayPalRefundId,
                    OrderId = orderId,
                    Status = existingRefund.Status ?? "COMPLETED",
                    Amount = existingRefund.Amount,
                    Currency = existingRefund.Currency,
                    RefundedAmount = payment.RefundedAmount,
                    PaymentState = order.PaymentState.ToString()
                };
            }
            if (existingRefund.Status == "UNKNOWN")
            {
                throw new PaymentOperationException(409, "A refund under this idempotency key has an unknown outcome. Check reconciliation before retrying.");
            }
            throw new PaymentOperationException(409, "A refund under this idempotency key is already in progress.");
        }

        var claimKey = $"refund:{orderId}:{key}";
        var claim = await TryAcquireClaimAsync(claimKey, "refund", orderId, cancellationToken);
        if (claim is null)
        {
            _context.ChangeTracker.Clear();
            var existing = await _context.RefundRecords.AsNoTracking().FirstOrDefaultAsync(
                r => r.OrderId == orderId && r.IdempotencyKey == key, cancellationToken);
            if (existing is not null && !string.IsNullOrWhiteSpace(existing.PayPalRefundId))
            {
                var (freshOrder, freshPayment) = await LoadOrderAndPaymentAsync(orderId, cancellationToken);
                return new RefundResult
                {
                    RefundId = existing.PayPalRefundId,
                    OrderId = orderId,
                    Status = existing.Status ?? "COMPLETED",
                    Amount = existing.Amount,
                    Currency = existing.Currency,
                    RefundedAmount = freshPayment?.RefundedAmount ?? payment.RefundedAmount,
                    PaymentState = (freshOrder?.PaymentState ?? order.PaymentState).ToString()
                };
            }
            throw new PaymentOperationException(409, "A refund under this idempotency key is already in progress.");
        }

        OperationClaim? lockClaim = null;
        RefundRecord? refundRecord = null;
        try
        {
            await _context.Entry(order).ReloadAsync(cancellationToken);
            await _context.Entry(payment).ReloadAsync(cancellationToken);

            var lockKey = $"refund-lock:{orderId}";
            var lockAcquired = false;
            for (var attempt = 0; attempt < 30 && !lockAcquired; attempt++)
            {
                lockClaim = await TryAcquireClaimAsync(lockKey, "refund-lock", orderId, cancellationToken);
                lockAcquired = lockClaim is not null;
                if (!lockAcquired)
                {
                    await Task.Delay(100, cancellationToken);
                }
            }
            if (!lockAcquired)
            {
                await ReleaseClaimAsync(claim);
                throw new PaymentOperationException(409, "Another refund for this order is in progress. Try again shortly.");
            }

            await _context.Entry(payment).ReloadAsync(cancellationToken);
            var captured = payment.CapturedAmount ?? payment.Amount;
            var remaining = RoundMoney(captured - payment.RefundedAmount);
            var amount = command.Amount.HasValue ? RoundMoney(command.Amount.Value) : remaining;
            if (amount <= 0)
            {
                throw new PaymentOperationException(422, "Refund amount must be positive.");
            }
            if (amount > remaining)
            {
                throw new PaymentOperationException(
                    422,
                    $"Refund amount {amount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.");
            }

            refundRecord = new RefundRecord(orderId, key, amount, payment.Currency);
            _context.RefundRecords.Add(refundRecord);
            await _context.SaveChangesAsync(cancellationToken);

            var customId = key.Length <= 127 ? key : Sha256Hex(key);
            var requestId = $"refund-{orderId}-{Guid.NewGuid():N}";
            var result = await _gateway.RefundCaptureAsync(
                payment.PayPalOrderId!,
                payment.CaptureId!,
                amount,
                payment.Currency,
                payment.InvoiceId,
                customId,
                requestId,
                cancellationToken);

            refundRecord.SetPayPalResult(result.RefundId, result.Status);
            var failedRefund = string.Equals(result.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(result.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
            if (!failedRefund)
            {
                payment.AddRefund(result.Amount);
                order.MarkRefunded(payment.RefundedAmount, payment.CapturedAmount ?? payment.Amount);
            }

            claim.Complete(result.RefundId);
            await ReleaseClaimAsync(lockClaim);
            lockClaim = null;
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded eShop order {OrderId} PayPal refund {RefundId} amount {Amount} status {Status}",
                orderId, result.RefundId, result.Amount, result.Status);

            return new RefundResult
            {
                RefundId = result.RefundId,
                OrderId = orderId,
                Status = result.Status ?? "COMPLETED",
                Amount = result.Amount,
                Currency = result.Currency,
                RefundedAmount = payment.RefundedAmount,
                PaymentState = order.PaymentState.ToString()
            };
        }
        catch (PaymentOperationException ex)
        {
            if (lockClaim is not null)
            {
                await ReleaseClaimAsync(lockClaim);
            }
            if (ex.OutcomeUnknown)
            {
                if (refundRecord is not null)
                {
                    refundRecord.SetStatus("UNKNOWN");
                    await _context.SaveChangesAsync(CancellationToken.None);
                }
                await MarkClaimUnknownAsync(claim, cancellationToken);
            }
            else
            {
                if (refundRecord is not null)
                {
                    _context.RefundRecords.Remove(refundRecord);
                }
                await ReleaseClaimAsync(claim);
            }
            throw;
        }
        catch (Exception ex)
        {
            if (lockClaim is not null)
            {
                await ReleaseClaimAsync(lockClaim);
            }
            if (refundRecord is not null)
            {
                refundRecord.SetStatus("UNKNOWN");
                await _context.SaveChangesAsync(CancellationToken.None);
            }
            await MarkClaimUnknownAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error while refunding order {OrderId}; outcome may be unknown.", orderId);
            throw new PaymentOperationException(502, "Refund outcome is unknown because of an unexpected error. Check reconciliation before retrying.", ex, outcomeUnknown: true);
        }
    }

    public async Task<IReadOnlyList<MyOrderDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.OrderPayments
            .AsNoTracking()
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken);
        var paymentByOrder = payments.ToDictionary(p => p.OrderId);

        return orders.Select(order =>
        {
            paymentByOrder.TryGetValue(order.Id, out var payment);
            return BuildMyOrderDto(order, payment);
        }).ToList();
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw new PaymentOperationException(400, "'to' must be greater than or equal to 'from'.");
        }

        var search = await _gateway.SearchTransactionsAsync(from, to, cancellationToken);

        var candidateInvoiceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tx in search.Transactions)
        {
            if (!string.IsNullOrWhiteSpace(tx.InvoiceId))
            {
                candidateInvoiceIds.Add(tx.InvoiceId!);
            }
            if (!string.IsNullOrWhiteSpace(tx.CustomField))
            {
                candidateInvoiceIds.Add(tx.CustomField!);
            }
        }

        var ordersInRange = await _context.Orders
            .AsNoTracking()
            .Where(o => o.OrderDate >= from && o.OrderDate <= to)
            .ToListAsync(cancellationToken);

        var candidateInvoiceList = candidateInvoiceIds.ToList();
        var candidateOrderIds = candidateInvoiceList.Count == 0
            ? new List<int>()
            : await _context.OrderPayments
                .AsNoTracking()
                .Where(p => candidateInvoiceList.Contains(p.InvoiceId))
                .Select(p => p.OrderId)
                .Distinct()
                .ToListAsync(cancellationToken);

        var idsToLoad = candidateOrderIds.Concat(ordersInRange.Select(o => o.Id)).Distinct().ToList();
        var allOrders = idsToLoad.Count == 0
            ? new List<Order>()
            : await _context.Orders.AsNoTracking().Where(o => idsToLoad.Contains(o.Id)).ToListAsync(cancellationToken);
        var orderById = allOrders.ToDictionary(o => o.Id);

        var payments = idsToLoad.Count == 0
            ? new List<OrderPayment>()
            : await _context.OrderPayments.AsNoTracking().Where(p => idsToLoad.Contains(p.OrderId)).ToListAsync(cancellationToken);
        var paymentByOrder = payments.ToDictionary(p => p.OrderId);

        var refunds = idsToLoad.Count == 0
            ? new List<RefundRecord>()
            : await _context.RefundRecords.AsNoTracking().Where(r => idsToLoad.Contains(r.OrderId)).ToListAsync(cancellationToken);

        var invoiceToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var payment in payments)
        {
            if (!string.IsNullOrWhiteSpace(payment.InvoiceId))
            {
                invoiceToOrder[payment.InvoiceId] = payment.OrderId;
            }
        }

        var payPalIdToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var payment in payments)
        {
            AddPayPalId(payPalIdToOrder, payment.PayPalOrderId, payment.OrderId);
            AddPayPalId(payPalIdToOrder, payment.AuthorizationId, payment.OrderId);
            AddPayPalId(payPalIdToOrder, payment.CaptureId, payment.OrderId);
        }
        foreach (var refund in refunds)
        {
            AddPayPalId(payPalIdToOrder, refund.PayPalRefundId, refund.OrderId);
        }

        var matchedOrderIds = new HashSet<int>();
        var matched = new List<ReconciliationMatchedDto>();
        var payPalOnly = new List<PayPalTransactionDto>();

        foreach (var tx in search.Transactions)
        {
            int? matchedOrderId = null;
            if (!string.IsNullOrWhiteSpace(tx.InvoiceId) &&
                invoiceToOrder.TryGetValue(tx.InvoiceId!, out var byInvoice))
            {
                matchedOrderId = byInvoice;
            }
            else if (!string.IsNullOrWhiteSpace(tx.CustomField) &&
                     invoiceToOrder.TryGetValue(tx.CustomField!, out var byCustom))
            {
                matchedOrderId = byCustom;
            }
            else if (!string.IsNullOrWhiteSpace(tx.TransactionId) && payPalIdToOrder.TryGetValue(tx.TransactionId!, out var byTransaction))
            {
                matchedOrderId = byTransaction;
            }
            else if (!string.IsNullOrWhiteSpace(tx.ReferenceId) && payPalIdToOrder.TryGetValue(tx.ReferenceId!, out var byReference))
            {
                matchedOrderId = byReference;
            }

            if (matchedOrderId.HasValue)
            {
                matchedOrderIds.Add(matchedOrderId.Value);
                orderById.TryGetValue(matchedOrderId.Value, out var order);
                matched.Add(new ReconciliationMatchedDto
                {
                    OrderId = matchedOrderId.Value,
                    PaymentState = order?.PaymentState.ToString() ?? "Unknown",
                    Transaction = tx
                });
            }
            else
            {
                payPalOnly.Add(tx);
            }
        }

        var eshopOnly = new List<ReconciliationEshopOnlyDto>();
        foreach (var order in ordersInRange)
        {
            if (matchedOrderIds.Contains(order.Id))
            {
                continue;
            }

            paymentByOrder.TryGetValue(order.Id, out var payment);
            var hasPayPalPresence = payment is not null &&
                (!string.IsNullOrWhiteSpace(payment.PayPalOrderId) ||
                 !string.IsNullOrWhiteSpace(payment.AuthorizationId) ||
                 !string.IsNullOrWhiteSpace(payment.CaptureId) ||
                 payment.RefundedAmount > 0 ||
                 order.PaymentState != OrderPaymentState.AwaitingPayment);
            if (!hasPayPalPresence)
            {
                continue;
            }

            eshopOnly.Add(new ReconciliationEshopOnlyDto
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = payment?.Amount ?? RoundMoney(order.Total()),
                Currency = payment?.Currency ?? _options.Currency,
                PaymentState = order.PaymentState.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                RefundedAmount = payment?.RefundedAmount ?? 0m
            });
        }

        return new ReconciliationReport
        {
            From = from,
            To = to,
            IsComplete = search.IsComplete,
            PagesFetched = search.PagesFetched,
            TotalPages = search.TotalPages,
            TotalItems = search.TotalItems,
            PayPalTransactions = search.Transactions.ToList(),
            Matched = matched,
            PayPalOnly = payPalOnly,
            EshopOnly = eshopOnly
        };
    }

    public async Task<SavedPaymentMethodResult> SavePaymentMethodAsync(
        string buyerId,
        SaveCardCommand command,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "Authenticated shopper identity is required.");
        }
        if (command.Card is null)
        {
            throw new PaymentOperationException(400, "Card details are required.");
        }

        var normalized = NormalizeCard(command.Card);
        var requestId = $"vault-{Guid.NewGuid():N}";
        var claimKey = $"savecard:{buyerId}:{requestId}";
        var claim = await TryAcquireClaimAsync(claimKey, "savecard", null, cancellationToken);
        if (claim is null)
        {
            throw new PaymentOperationException(409, "Saving this card is already in progress.");
        }

        try
        {
            var result = await _gateway.SaveCardAsync(normalized.Details, buyerId, requestId, cancellationToken);
            var saved = new SavedPaymentMethod(
                buyerId,
                result.TokenId,
                result.Brand ?? normalized.Brand,
                result.Last4 ?? normalized.Last4,
                result.Expiry ?? normalized.Details.Expiry,
                result.CardholderName ?? normalized.Details.CardholderName);
            _context.SavedPaymentMethods.Add(saved);
            claim.Complete(saved.PayPalTokenId);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Saved payment method {PaymentMethodId} for buyer {BuyerId} brand {Brand} last4 {Last4}",
                saved.Id, buyerId, saved.Brand, saved.Last4);

            return MapSavedPaymentMethod(saved);
        }
        catch (PaymentOperationException ex)
        {
            if (ex.OutcomeUnknown)
            {
                await MarkClaimUnknownAsync(claim, cancellationToken);
            }
            else
            {
                await ReleaseClaimAsync(claim);
            }
            throw;
        }
        catch (Exception ex)
        {
            await MarkClaimUnknownAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error while saving card for buyer {BuyerId}; outcome may be unknown.", buyerId);
            throw new PaymentOperationException(502, "Card save outcome is unknown because of an unexpected error.", ex, outcomeUnknown: true);
        }
    }

    public async Task<IReadOnlyList<SavedPaymentMethodDto>> ListPaymentMethodsAsync(
        string buyerId,
        CancellationToken cancellationToken)
    {
        var methods = await _context.SavedPaymentMethods
            .AsNoTracking()
            .Where(m => m.BuyerId == buyerId && m.DeletedAt == null)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken);
        return methods.Select(MapSavedPaymentMethodDto).ToList();
    }

    public async Task DeletePaymentMethodAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken)
    {
        var method = await _context.SavedPaymentMethods.FirstOrDefaultAsync(
            m => m.Id == paymentMethodId && m.BuyerId == buyerId && m.DeletedAt == null,
            cancellationToken);
        if (method is null)
        {
            throw new PaymentOperationException(404, "Saved payment method not found.");
        }

        await _gateway.DeleteSavedCardAsync(method.PayPalTokenId, cancellationToken);
        method.MarkDeleted();
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted saved payment method {PaymentMethodId} for buyer {BuyerId}", method.Id, buyerId);
    }

    private async Task<PayPalCaptureResult> CaptureAsync(
        Order order,
        OrderPayment payment,
        CancellationToken cancellationToken)
    {
        return await _gateway.CaptureAuthorizationAsync(
            payment.PayPalOrderId!,
            payment.AuthorizationId!,
            payment.Amount,
            payment.Currency,
            payment.InvoiceId,
            $"cap-{order.Id}-{Guid.NewGuid():N}",
            cancellationToken);
    }

    private async Task RenewAuthorizationAsync(
        Order order,
        OrderPayment payment,
        CancellationToken cancellationToken)
    {
        try
        {
            var renewed = await _gateway.ReauthorizeAsync(
                payment.PayPalOrderId!,
                payment.AuthorizationId!,
                payment.Amount,
                payment.Currency,
                $"reauth-{order.Id}-{Guid.NewGuid():N}",
                cancellationToken);
            if (string.IsNullOrWhiteSpace(renewed.AuthorizationId))
            {
                throw new PaymentOperationException(
                    409,
                    "The payment authorization has expired and can no longer be renewed. Cancel the order or have the shopper pay again.");
            }

            payment.SetAuthorization(renewed.AuthorizationId, renewed.Status, renewed.ExpirationTime);
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Renewed PayPal authorization for eShop order {OrderId} to {AuthorizationId}",
                order.Id, renewed.AuthorizationId);
        }
        catch (PaymentOperationException ex) when (ex.StatusCode is 400 or 404 or 409 or 422)
        {
            throw new PaymentOperationException(
                409,
                "The payment authorization has expired and can no longer be renewed. Cancel the order or have the shopper pay again.",
                ex);
        }
    }

    private static bool IsAuthorizationStale(OrderPayment payment)
    {
        if (payment.AuthorizedAt.HasValue && payment.AuthorizedAt.Value.AddDays(3) <= DateTimeOffset.UtcNow)
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(payment.AuthorizationExpirationTime) &&
            DateTimeOffset.TryParse(payment.AuthorizationExpirationTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiration) &&
            expiration <= DateTimeOffset.UtcNow)
        {
            return true;
        }
        return false;
    }

    private async Task<(Order? order, OrderPayment? payment)> LoadOrderAndPaymentAsync(
        int orderId,
        CancellationToken cancellationToken)
    {
        var order = await _context.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        var payment = await _context.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        return (order, payment);
    }

    private async Task<OperationClaim?> TryAcquireClaimAsync(
        string key,
        string operation,
        int? orderId,
        CancellationToken cancellationToken)
    {
        var claim = new OperationClaim(key, operation, orderId);
        try
        {
            _context.OperationClaims.Add(claim);
            await _context.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            var entry = _context.Entry(claim);
            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
            return null;
        }
    }

    private async Task ReleaseClaimAsync(OperationClaim? claim)
    {
        if (claim is null)
        {
            return;
        }

        try
        {
            var entry = _context.Entry(claim);
            if (entry.State == EntityState.Detached)
            {
                _context.OperationClaims.Attach(claim);
            }
            _context.OperationClaims.Remove(claim);
            await _context.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release operation claim {ClaimKey}", claim.Key);
        }
    }

    private async Task MarkClaimUnknownAsync(OperationClaim? claim, CancellationToken cancellationToken)
    {
        if (claim is null)
        {
            return;
        }

        try
        {
            var entry = _context.Entry(claim);
            if (entry.State == EntityState.Detached)
            {
                _context.OperationClaims.Attach(claim);
            }
            claim.MarkUnknown();
            await _context.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not mark operation claim {ClaimKey} unknown", claim.Key);
        }
    }

    private static bool IsClaimConflict(Exception ex)
    {
        if (ex is DbUpdateException)
        {
            return true;
        }

        var text = ex.ToString();
        return text.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unique", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("same key", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("already tracked", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("already been added", StringComparison.OrdinalIgnoreCase) ||
               (ex is InvalidOperationException && text.Contains("key", StringComparison.OrdinalIgnoreCase)) ||
               (ex is ArgumentException && text.Contains("key", StringComparison.OrdinalIgnoreCase));
    }

    private static PaymentResult BuildPaymentResult(Order order, OrderPayment? payment)
    {
        return new PaymentResult
        {
            OrderId = order.Id,
            PaymentState = order.PaymentState.ToString(),
            Currency = payment?.Currency ?? string.Empty,
            Amount = payment?.Amount ?? RoundMoney(order.Total()),
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpirationTime = payment?.AuthorizationExpirationTime,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m,
            CardBrand = payment?.CardBrand,
            CardLast4 = payment?.CardLast4
        };
    }

    private MyOrderDto BuildMyOrderDto(Order order, OrderPayment? payment)
    {
        return new MyOrderDto
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = payment?.Amount ?? RoundMoney(order.Total()),
            Currency = payment?.Currency ?? _options.Currency,
            PaymentState = order.PaymentState.ToString(),
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m,
            CardBrand = payment?.CardBrand,
            CardLast4 = payment?.CardLast4,
            Items = order.OrderItems.Select(i => new MyOrderItemDto
            {
                ProductName = i.ItemOrdered.ProductName,
                Units = i.Units,
                UnitPrice = i.UnitPrice
            }).ToList()
        };
    }

    private static SavedPaymentMethodResult MapSavedPaymentMethod(SavedPaymentMethod method)
    {
        return new SavedPaymentMethodResult
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    private static SavedPaymentMethodDto MapSavedPaymentMethodDto(SavedPaymentMethod method)
    {
        return new SavedPaymentMethodDto
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    private static (PayPalCardDetails Details, string Brand, string Last4) NormalizeCard(CardPaymentRequest card)
    {
        var cardholderName = !string.IsNullOrWhiteSpace(card.CardholderName) ? card.CardholderName : card.Name;
        if (string.IsNullOrWhiteSpace(cardholderName))
        {
            throw new PaymentOperationException(400, "Cardholder name is required.");
        }

        var rawNumber = !string.IsNullOrWhiteSpace(card.CardNumber) ? card.CardNumber : card.Number ?? string.Empty;
        var digits = new string(rawNumber.Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        }

        var rawSecurityCode = !string.IsNullOrWhiteSpace(card.SecurityCode) ? card.SecurityCode : card.Cvv;
        var securityCode = rawSecurityCode?.Trim() ?? string.Empty;
        if (securityCode.Length < 3 || securityCode.Length > 4 || !securityCode.All(char.IsDigit))
        {
            throw new PaymentOperationException(400, "Security code must be 3 or 4 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        var last4 = digits[^4..];
        var brand = DetectBrand(digits);

        var address = card.BillingAddress is null
            ? null
            : new BillingAddressDto
            {
                AddressLine1 = card.BillingAddress.AddressLine1,
                AddressLine2 = card.BillingAddress.AddressLine2,
                City = card.BillingAddress.City,
                State = card.BillingAddress.State,
                PostalCode = card.BillingAddress.PostalCode,
                CountryCode = string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode)
                    ? "US"
                    : card.BillingAddress.CountryCode.Trim().ToUpperInvariant()
            };

        return (
            new PayPalCardDetails
            {
                CardholderName = cardholderName.Trim(),
                CardNumber = digits,
                Expiry = expiry,
                SecurityCode = securityCode,
                BillingAddress = address
            },
            brand,
            last4);
    }

    private static string NormalizeExpiry(string? raw)
    {
        var value = raw?.Trim() ?? string.Empty;
        int year;
        int month;

        if (value.Length == 7 && value[4] == '-' &&
            int.TryParse(value.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out year) &&
            int.TryParse(value.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out month))
        {
        }
        else if (value.Contains('/', StringComparison.Ordinal) || value.Contains('-', StringComparison.Ordinal))
        {
            var parts = value.Split('/', '-');
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out month) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out year))
            {
                throw new PaymentOperationException(400, "Card expiry must be in YYYY-MM or MM/YYYY format.");
            }
            if (year < 100)
            {
                year += 2000;
            }
        }
        else
        {
            throw new PaymentOperationException(400, "Card expiry must be in YYYY-MM or MM/YYYY format.");
        }

        if (month < 1 || month > 12)
        {
            throw new PaymentOperationException(400, "Card expiry month is invalid.");
        }

        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw new PaymentOperationException(400, "Card expiry is in the past.");
        }

        return $"{year:0000}-{month:00}";
    }

    private static string DetectBrand(string digits)
    {
        if (digits.StartsWith("4", StringComparison.Ordinal)) return "VISA";
        if (digits.StartsWith("5", StringComparison.Ordinal) || digits.StartsWith("2", StringComparison.Ordinal)) return "MASTERCARD";
        if (digits.StartsWith("34", StringComparison.Ordinal) || digits.StartsWith("37", StringComparison.Ordinal)) return "AMEX";
        if (digits.StartsWith("6011", StringComparison.Ordinal) || digits.StartsWith("65", StringComparison.Ordinal)) return "DISCOVER";
        return "UNKNOWN";
    }

    private static decimal RoundMoney(decimal value)
        => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string ValueOrDefault(string? value)
        => string.IsNullOrWhiteSpace(value) ? "N/A" : value.Trim();

    private static string Sha256Hex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static void AddPayPalId(Dictionary<string, int> map, string? id, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            map[id] = orderId;
        }
    }
}
