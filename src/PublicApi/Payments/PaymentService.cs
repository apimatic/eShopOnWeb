using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentService
{
    private readonly CatalogContext _context;
    private readonly IPayPalGateway _gateway;
    private readonly PayPalOptions _options;
    private readonly PaymentOperationLock _operationLock;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPayPalGateway gateway,
        PayPalOptions options,
        PaymentOperationLock operationLock,
        IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _gateway = gateway;
        _options = options;
        _operationLock = operationLock;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    public async Task<OrderResponseDto> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken)
    {
        if (request.Items is null || request.Items.Count == 0)
        {
            throw new PaymentException(400, "EmptyOrder", "At least one catalog item is required.");
        }

        var requestedItems = request.Items
            .Select(item => new
            {
                CatalogItemId = item.CatalogItemId != 0 ? item.CatalogItemId : item.ProductId,
                item.Quantity
            })
            .ToList();

        if (requestedItems.Any(item => item.CatalogItemId <= 0 || item.Quantity <= 0))
        {
            throw new PaymentException(400, "InvalidOrderItems", "Each order item needs a valid catalogItemId and a quantity greater than zero.");
        }

        var catalogItemIds = requestedItems.Select(item => item.CatalogItemId).Distinct().ToList();
        var catalogItems = await _context.CatalogItems
            .Where(item => catalogItemIds.Contains(item.Id))
            .ToListAsync(cancellationToken);

        if (catalogItems.Count != catalogItemIds.Count)
        {
            throw new PaymentException(400, "CatalogItemNotFound", "One or more catalog items do not exist.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requested in requestedItems)
        {
            var catalogItem = catalogItems.First(item => item.Id == requested.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requested.Quantity));
        }

        var address = MapShippingAddress(request.ShippingAddress);
        var order = new Order(buyerId, address, orderItems);
        order.SetPaymentCurrency(_options.CurrencyCode);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for buyer {BuyerId} with total {Total} {Currency}",
            order.Id, buyerId, order.Total(), _options.CurrencyCode);

        return MapOrder(order);
    }

    public async Task<IReadOnlyList<OrderResponseDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _context.Orders
            .Where(order => order.BuyerId == buyerId)
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Refunds)
            .OrderByDescending(order => order.OrderDate)
            .ToListAsync(cancellationToken);

        return orders.Select(MapOrder).ToList();
    }

    public async Task<OrderResponseDto> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        using var _ = await _operationLock.AcquireAsync($"pay:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentException(404, "OrderNotFound", "Order was not found.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled)
        {
            throw new PaymentException(409, "OrderCancelled", "The order is cancelled and cannot be paid.");
        }

        if (order.PaymentStatus != OrderPaymentStatus.AwaitingPayment)
        {
            return MapOrder(order);
        }

        var currency = order.PaymentCurrency ?? _options.CurrencyCode;
        var total = RoundMoney(order.Total());
        if (total <= 0m)
        {
            throw new PaymentException(400, "InvalidOrderTotal", "The order total must be greater than zero.");
        }

        PayPalCardDetails? card = null;
        string? vaultTokenId = null;
        if (request.PaymentMethodId.HasValue)
        {
            var savedCard = await _context.PaymentMethods
                .FirstOrDefaultAsync(method => method.Id == request.PaymentMethodId.Value && method.BuyerId == buyerId && !method.IsDeleted, cancellationToken);
            if (savedCard is null)
            {
                throw new PaymentException(404, "PaymentMethodNotFound", "Saved payment method was not found.");
            }

            vaultTokenId = savedCard.PaymentTokenId;
        }
        else
        {
            card = PaymentInputParser.ResolveCard(request.Card, request);
            if (card is null)
            {
                throw new PaymentException(400, "PaymentSourceRequired", "Card details or a saved paymentMethodId are required.");
            }

            ValidateCardExpiry(card.Expiry);
        }

        var claim = await TryClaimAsync($"pay:{orderId}", "pay", orderId, cancellationToken);
        if (claim is null)
        {
            var current = await ReloadOrderAsync(orderId, cancellationToken);
            if (current is not null && current.PaymentStatus != OrderPaymentStatus.AwaitingPayment)
            {
                return MapOrder(current);
            }

            throw new PaymentException(409, "PaymentInProgress", "Payment for this order is already in progress.");
        }

        try
        {
            var payPalOrderId = order.PayPalOrderId;
            var reference = OrderReference(order);
            if (string.IsNullOrWhiteSpace(payPalOrderId))
            {
                var created = await _gateway.CreateOrderAsync(
                    total,
                    currency,
                    $"eShop order {order.Id}",
                    $"eshop-order-{order.Id}-{reference}",
                    $"eshop-invoice-{order.Id}-{reference}",
                    $"eshop-{reference}-create",
                    cancellationToken);

                if (created.RequiresBrowserApproval)
                {
                    throw new PaymentException(422, "BrowserApprovalRequired", "PayPal requires shopper browser approval (payer-action) before payment can continue; browser approval is not supported.");
                }

                if (string.IsNullOrWhiteSpace(created.PayPalOrderId))
                {
                    throw new PaymentException(502, "PayPalOrderMissing", "PayPal did not return an order id.");
                }

                order.SetPayPalOrderId(created.PayPalOrderId);
                await _context.SaveChangesAsync(cancellationToken);
                payPalOrderId = created.PayPalOrderId;
            }

            var authorization = await _gateway.AuthorizeOrderAsync(
                payPalOrderId,
                card,
                vaultTokenId,
                total,
                currency,
                $"eshop-{OrderReference(order)}-authorize",
                cancellationToken);

            if (authorization.RequiresBrowserApproval)
            {
                throw new PaymentException(422, "BrowserApprovalRequired", "PayPal requires shopper browser approval (payer-action) to authorize this card; browser approval is not supported.");
            }

            if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
            {
                throw new PaymentException(502, "PayPalAuthorizationMissing", "PayPal did not return an authorization id.");
            }

            order.RecordAuthorization(
                payPalOrderId,
                authorization.AuthorizationId,
                authorization.Status,
                authorization.ExpiresAt,
                authorization.Currency ?? currency,
                DateTimeOffset.UtcNow);
            claim.Completed = true;
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Authorized order {OrderId} with PayPal authorization {AuthorizationId}, amount {Amount} {Currency}",
                order.Id, authorization.AuthorizationId, total, currency);

            return MapOrder(order);
        }
        catch (PayPalGatewayException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            if (ex.OutcomeUnknown)
            {
                throw new PaymentException(502, "PaymentOutcomeUnknown", ex.Message);
            }

            throw;
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<OrderResponseDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _operationLock.AcquireAsync($"fulfil:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "OrderNotFound", "Order was not found.");
        }

        if (order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled)
        {
            return MapOrder(order);
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled)
        {
            throw new PaymentException(409, "OrderCancelled", "The order is cancelled and cannot be fulfilled.");
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(409, "OrderNotAuthorized", "The order has no active payment authorization; pay the order before fulfilment.");
        }

        var claim = await TryClaimAsync($"fulfil:{orderId}", "fulfil", orderId, cancellationToken);
        if (claim is null)
        {
            var current = await ReloadOrderAsync(orderId, cancellationToken);
            if (current is not null && current.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled)
            {
                return MapOrder(current);
            }

            throw new PaymentException(409, "FulfilmentInProgress", "Fulfilment for this order is already in progress.");
        }

        try
        {
            var currency = order.PaymentCurrency ?? _options.CurrencyCode;
            var total = RoundMoney(order.Total());
            var authorizationId = order.PayPalAuthorizationId!;

            var authorization = await _gateway.GetAuthorizationAsync(authorizationId, cancellationToken);
            order.RecordAuthorizationStatus(authorization.Status, authorization.ExpiresAt);

            if (IsTerminalAuthorizationStatus(authorization.Status))
            {
                throw new PaymentException(409, "AuthorizationNotValid",
                    $"PayPal authorization {authorizationId} is {authorization.Status} and can no longer be captured; cancel the order or collect a new payment.");
            }

            if (string.Equals(authorization.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                var snapshot = await _gateway.GetOrderAsync(order.PayPalOrderId ?? string.Empty, cancellationToken);
                var capture = snapshot.Captures.FirstOrDefault();
                if (capture is not null)
                {
                    order.RecordCapture(capture.CaptureId, capture.Status, capture.Amount, capture.Currency, capture.PayPalFee, capture.NetAmount, DateTimeOffset.UtcNow);
                    claim.Completed = true;
                    await _context.SaveChangesAsync(cancellationToken);
                    return MapOrder(order);
                }
            }

            if (IsAuthorizationStale(authorization))
            {
                authorizationId = await RenewAuthorizationAsync(order, authorizationId, total, currency, authorization.ExpiresAt, cancellationToken);
            }

            PayPalCaptureResult captureResult;
            try
            {
                captureResult = await CaptureAsync(order, authorizationId, total, currency, cancellationToken);
            }
            catch (PayPalGatewayException ex) when (ex.Kind == PayPalFailureKind.ProviderRejected && IsAuthorizationExpiredError(ex))
            {
                authorizationId = await RenewAuthorizationAsync(order, authorizationId, total, currency, null, cancellationToken);
                captureResult = await CaptureAsync(order, authorizationId, total, currency, cancellationToken);
            }

            if (!string.Equals(captureResult.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentException(409, "CaptureNotCompleted",
                    $"PayPal capture {captureResult.CaptureId} returned status {captureResult.Status}; the order was not fulfilled.");
            }

            order.RecordCapture(
                captureResult.CaptureId,
                captureResult.Status,
                captureResult.Amount,
                captureResult.Currency,
                captureResult.PayPalFee,
                captureResult.NetAmount,
                DateTimeOffset.UtcNow);
            claim.Completed = true;
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Fulfilled order {OrderId}: capture {CaptureId}, captured {CapturedAmount} {Currency}, fee {Fee}, net {Net}",
                order.Id,
                captureResult.CaptureId,
                captureResult.Amount,
                captureResult.Currency,
                captureResult.PayPalFee,
                captureResult.NetAmount);

            return MapOrder(order);
        }
        catch (PayPalGatewayException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            if (ex.Kind == PayPalFailureKind.ProviderRejected)
            {
                if (IsAuthorizationExpiredError(ex))
                {
                    throw new PaymentException(409, "AuthorizationNotRenewable",
                        $"PayPal authorization could not be renewed ({ex.Message}); cancel the order or collect a new payment.");
                }

                throw new PaymentException(409, "CaptureRejected", $"PayPal could not capture the order: {ex.Message}");
            }

            if (ex.OutcomeUnknown)
            {
                throw new PaymentException(502, "PaymentOutcomeUnknown", ex.Message);
            }

            throw;
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<OrderResponseDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _operationLock.AcquireAsync($"cancel:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "OrderNotFound", "Order was not found.");
        }

        if (order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled ||
            order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            throw new PaymentException(409, "OrderAlreadyFulfilled", "The order is already fulfilled; use the refunds endpoint instead of cancel.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled)
        {
            return MapOrder(order);
        }

        var claim = await TryClaimAsync($"cancel:{orderId}", "cancel", orderId, cancellationToken);
        if (claim is null)
        {
            var current = await ReloadOrderAsync(orderId, cancellationToken);
            if (current is not null && current.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                return MapOrder(current);
            }

            throw new PaymentException(409, "CancellationInProgress", "Cancellation for this order is already in progress.");
        }

        try
        {
            if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                order.RecordCancellation(null, DateTimeOffset.UtcNow);
                claim.Completed = true;
                await _context.SaveChangesAsync(cancellationToken);
                return MapOrder(order);
            }

            var authorizationId = order.PayPalAuthorizationId!;
            try
            {
                var voided = await _gateway.VoidAuthorizationAsync(authorizationId, $"eshop-{OrderReference(order)}-void", cancellationToken);
                order.RecordCancellation(voided.Status, DateTimeOffset.UtcNow);
            }
            catch (PayPalGatewayException ex) when (ex.Kind == PayPalFailureKind.ProviderRejected)
            {
                var current = await _gateway.GetAuthorizationAsync(authorizationId, cancellationToken);
                var noFundsHeld = string.Equals(current.Status, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
                    (current.ExpiresAt.HasValue && current.ExpiresAt.Value <= DateTimeOffset.UtcNow);
                if (!noFundsHeld)
                {
                    throw new PaymentException(409, "CancellationFailed", $"PayPal could not release authorization {authorizationId}: {ex.Message}");
                }

                order.RecordCancellation(current.Status, DateTimeOffset.UtcNow);
            }

            claim.Completed = true;
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Cancelled order {OrderId} and released authorization {AuthorizationId}", order.Id, authorizationId);
            return MapOrder(order);
        }
        catch (PayPalGatewayException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            if (ex.OutcomeUnknown)
            {
                throw new PaymentException(502, "PaymentOutcomeUnknown", ex.Message);
            }

            throw;
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<RefundOrderResponse> RefundOrderAsync(string buyerId, bool isAdmin, int orderId, RefundOrderRequest request, CancellationToken cancellationToken)
    {
        var rawKey = request.IdempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            throw new PaymentException(400, "IdempotencyKeyRequired", "An idempotency key is required for refunds.");
        }

        var idempotencyKey = rawKey.Length <= 200 ? rawKey : Sha256Hex(rawKey);
        using var _ = await _operationLock.AcquireAsync($"refund:{orderId}:{idempotencyKey}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || (!isAdmin && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)))
        {
            throw new PaymentException(404, "OrderNotFound", "Order was not found.");
        }

        var existing = order.Refunds.FirstOrDefault(refund => string.Equals(refund.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (request.Amount.HasValue && RoundMoney(request.Amount.Value) != existing.Amount)
            {
                throw new PaymentException(409, "IdempotencyKeyConflict", "This idempotency key was already used for a different refund amount.");
            }

            return MapRefundResponse(order, existing);
        }

        if (order.PayPalCaptureId is null || order.CapturedAmount is null ||
            order.PaymentStatus is not (OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded))
        {
            throw new PaymentException(409, "NoCapturedPayment", "The order has no captured payment to refund.");
        }

        var captured = order.CapturedAmount.Value;
        var remaining = RoundMoney(captured - order.RefundedAmount);
        if (remaining <= 0m)
        {
            throw new PaymentException(409, "AlreadyRefunded", "The order has already been fully refunded.");
        }

        var amount = request.Amount.HasValue ? RoundMoney(request.Amount.Value) : remaining;
        if (amount <= 0m)
        {
            throw new PaymentException(400, "InvalidRefundAmount", "Refund amount must be greater than zero.");
        }

        if (amount > remaining)
        {
            throw new PaymentException(409, "RefundExceedsCaptured",
                $"Refund amount {amount.ToString(CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString(CultureInfo.InvariantCulture)}.");
        }

        var claim = await TryClaimAsync($"refund:{orderId}:{idempotencyKey}", "refund", orderId, cancellationToken);
        if (claim is null)
        {
            _context.ChangeTracker.Clear();
            var current = await LoadOrderAsync(orderId, cancellationToken);
            var stored = current?.Refunds.FirstOrDefault(refund => string.Equals(refund.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (stored is not null)
            {
                if (request.Amount.HasValue && RoundMoney(request.Amount.Value) != stored.Amount)
                {
                    throw new PaymentException(409, "IdempotencyKeyConflict", "This idempotency key was already used for a different refund amount.");
                }

                return MapRefundResponse(current!, stored);
            }

            throw new PaymentException(409, "RefundInProgress", "A refund with this idempotency key is already in progress.");
        }

        try
        {
            var currency = order.PaymentCurrency ?? _options.CurrencyCode;
            var hash = Sha256Hex(idempotencyKey)[..16];
            var reference = OrderReference(order);
            var customId = $"eshop-order-{order.Id}-{reference}-{hash}";
            var requestId = $"eshop-{reference}-refund-{hash}";

            var result = await _gateway.RefundCaptureAsync(
                order.PayPalOrderId ?? string.Empty,
                order.PayPalCaptureId!,
                amount,
                currency,
                customId,
                requestId,
                cancellationToken);

            if (string.Equals(result.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(result.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentException(409, "RefundRejected", $"PayPal refund status is {result.Status}.");
            }

            if (string.IsNullOrWhiteSpace(result.RefundId))
            {
                throw new PaymentException(502, "RefundIdMissing", "PayPal did not return a refund id.");
            }

            var refund = new OrderRefund(
                order.Id,
                result.RefundId,
                amount,
                result.Currency ?? currency,
                result.Status,
                idempotencyKey,
                DateTimeOffset.UtcNow,
                result.PayPalFee,
                result.NetAmount);

            _context.OrderRefunds.Add(refund);
            order.RecordRefund(refund);
            claim.Completed = true;
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded order {OrderId}: refund {RefundId}, amount {Amount} {Currency}, status {Status}, total refunded {RefundedAmount}",
                order.Id,
                result.RefundId,
                amount,
                currency,
                result.Status,
                order.RefundedAmount);

            return MapRefundResponse(order, refund);
        }
        catch (PayPalGatewayException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            if (ex.OutcomeUnknown)
            {
                throw new PaymentException(502, "RefundOutcomeUnknown", ex.Message);
            }

            throw;
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<PaymentMethodDto> SavePaymentMethodAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken)
    {
        var card = PaymentInputParser.ResolveCard(request.Card, request);
        if (card is null)
        {
            throw new PaymentException(400, "CardDetailsRequired", "Cardholder name, card number, expiry and security code are required.");
        }

        ValidateCardExpiry(card.Expiry);

        var tokenResult = await _gateway.CreatePaymentTokenAsync(
            card,
            SanitizeCustomerId(buyerId),
            $"eshop-token-{Guid.NewGuid():N}",
            cancellationToken);

        var last4 = tokenResult.Last4 ?? PaymentInputParser.Last4(card.Number);
        var brand = tokenResult.Brand;
        var expiry = tokenResult.Expiry ?? card.Expiry;
        var cardholderName = tokenResult.CardholderName ?? card.Name;
        var alias = string.IsNullOrWhiteSpace(request.Alias)
            ? string.Join(" ", new[] { brand, string.IsNullOrWhiteSpace(last4) ? null : $"ending {last4}" }.Where(part => !string.IsNullOrWhiteSpace(part)))
            : request.Alias.Trim();

        var paymentMethod = new PaymentMethod(
            buyerId,
            tokenResult.TokenId,
            last4,
            brand,
            expiry,
            cardholderName,
            string.IsNullOrWhiteSpace(alias) ? null : alias,
            DateTimeOffset.UtcNow);

        _context.PaymentMethods.Add(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Saved payment method {PaymentMethodId} for buyer {BuyerId}: {Brand} ending {Last4}",
            paymentMethod.Id, buyerId, brand ?? "card", last4 ?? "****");

        return MapPaymentMethod(paymentMethod);
    }

    public async Task<IReadOnlyList<PaymentMethodDto>> ListPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _context.PaymentMethods
            .Where(method => method.BuyerId == buyerId && !method.IsDeleted)
            .OrderByDescending(method => method.CreatedAt)
            .ToListAsync(cancellationToken);

        return methods.Select(MapPaymentMethod).ToList();
    }

    public async Task<DeletePaymentMethodResponse> DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(method => method.Id == paymentMethodId, cancellationToken);

        if (paymentMethod is null || !string.Equals(paymentMethod.BuyerId, buyerId, StringComparison.Ordinal) || paymentMethod.IsDeleted)
        {
            throw new PaymentException(404, "PaymentMethodNotFound", "Saved payment method was not found.");
        }

        await _gateway.DeletePaymentTokenAsync(paymentMethod.PaymentTokenId, cancellationToken);
        paymentMethod.MarkDeleted();
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted payment method {PaymentMethodId} for buyer {BuyerId}", paymentMethod.Id, buyerId);
        return new DeletePaymentMethodResponse { PaymentMethodId = paymentMethod.Id, Deleted = true };
    }

    public async Task<ReconciliationResponse> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (fromUtc > toUtc)
        {
            throw new PaymentException(400, "InvalidDateRange", "The 'from' date-time must be earlier than or equal to the 'to' date-time.");
        }

        var paypal = await _gateway.SearchTransactionsAsync(fromUtc, toUtc, cancellationToken);

        var orders = await _context.Orders
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Refunds)
            .ToListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(order => order.Id);
        var transactionDtos = new List<ReconciliationPayPalTransactionDto>();
        var matchedTransactionIdsByOrder = new Dictionary<int, List<string>>();

        foreach (var transaction in paypal.Transactions)
        {
            var match = MatchTransactionToOrder(transaction, ordersById, orders);
            var dto = new ReconciliationPayPalTransactionDto
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                ReferenceIdType = transaction.ReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                InitiationDate = transaction.InitiationDate,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                FeeAmount = transaction.FeeAmount,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                MatchedOrderId = match.OrderId,
                MatchStatus = match.OrderId.HasValue ? "matched" : "unmatched_paypal",
                MatchReason = match.Reason
            };
            transactionDtos.Add(dto);

            if (match.OrderId.HasValue)
            {
                if (!matchedTransactionIdsByOrder.TryGetValue(match.OrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedTransactionIdsByOrder[match.OrderId.Value] = list;
                }

                if (!string.IsNullOrWhiteSpace(transaction.TransactionId))
                {
                    list.Add(transaction.TransactionId!);
                }
            }
        }

        var eshopOrdersInRange = orders
            .Where(order => IsOrderInRange(order, fromUtc, toUtc))
            .OrderBy(order => order.Id)
            .ToList();

        var orderDtos = new List<ReconciliationEshopOrderDto>();
        foreach (var order in eshopOrdersInRange)
        {
            matchedTransactionIdsByOrder.TryGetValue(order.Id, out var matchedIds);
            matchedIds ??= new List<string>();
            orderDtos.Add(new ReconciliationEshopOrderDto
            {
                OrderId = order.Id,
                Total = RoundMoney(order.Total()),
                Currency = order.PaymentCurrency ?? _options.CurrencyCode,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfillmentStatus = order.FulfillmentStatus.ToString(),
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.PayPalAuthorizationId,
                CaptureId = order.PayPalCaptureId,
                PaidAt = order.PaidAt,
                FulfilledAt = order.FulfilledAt,
                CancelledAt = order.CancelledAt,
                MatchedPayPalTransactionIds = matchedIds,
                MatchStatus = matchedIds.Count > 0 ? "matched" : "unmatched_eshop"
            });
        }

        var response = new ReconciliationResponse
        {
            From = fromUtc,
            To = toUtc,
            PaypalTransactions = transactionDtos,
            EshopOrders = orderDtos,
            UnmatchedPaypalTransactions = transactionDtos.Where(t => !t.MatchedOrderId.HasValue).ToList(),
            UnmatchedEshopOrders = orderDtos.Where(o => o.MatchStatus == "unmatched_eshop").ToList(),
            Summary = new ReconciliationSummaryDto
            {
                PaypalTransactionCount = transactionDtos.Count,
                MatchedPaypalTransactionCount = transactionDtos.Count(t => t.MatchedOrderId.HasValue),
                UnmatchedPaypalTransactionCount = transactionDtos.Count(t => !t.MatchedOrderId.HasValue),
                EshopOrderCount = orderDtos.Count,
                MatchedEshopOrderCount = orderDtos.Count(o => o.MatchStatus == "matched"),
                UnmatchedEshopOrderCount = orderDtos.Count(o => o.MatchStatus == "unmatched_eshop")
            },
            PaypalTotalItems = paypal.TotalItems,
            PaypalTotalPages = paypal.TotalPages,
            ReturnedTransactions = paypal.Transactions.Count,
            PagesFetched = paypal.PagesFetched,
            Truncated = paypal.Truncated,
            TruncationReason = paypal.TruncationReason,
            ReportingLagNote = "PayPal transaction reporting can lag live activity; an empty or partial result for a very recent range may not indicate missing payments."
        };

        _logger.LogInformation(
            "Reconciliation for {From} to {To}: {PaypalCount} PayPal transactions ({Matched} matched), {OrderCount} eShop orders ({UnmatchedOrders} unmatched), pages {Pages}, truncated {Truncated}",
            fromUtc, toUtc, response.Summary.PaypalTransactionCount, response.Summary.MatchedPaypalTransactionCount,
            response.Summary.EshopOrderCount, response.Summary.UnmatchedEshopOrderCount, response.PagesFetched, response.Truncated);

        return response;
    }

    private async Task<string> RenewAuthorizationAsync(
        Order order,
        string authorizationId,
        decimal total,
        string currency,
        DateTimeOffset? staleExpiry,
        CancellationToken cancellationToken)
    {
        var suffix = staleExpiry.HasValue
            ? staleExpiry.Value.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            : Guid.NewGuid().ToString("N")[..12];
        var requestId = $"eshop-{OrderReference(order)}-reauth-{suffix}";
        try
        {
            var renewed = await _gateway.ReauthorizeAsync(authorizationId, total, currency, requestId, cancellationToken);
            var newAuthorizationId = string.IsNullOrWhiteSpace(renewed.AuthorizationId) ? authorizationId : renewed.AuthorizationId;
            order.RecordReauthorization(newAuthorizationId, renewed.Status, renewed.ExpiresAt);
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Renewed stale PayPal authorization {OldAuthorizationId} -> {NewAuthorizationId} for order {OrderId}",
                authorizationId, newAuthorizationId, order.Id);
            return newAuthorizationId;
        }
        catch (PayPalGatewayException ex) when (ex.Kind == PayPalFailureKind.ProviderRejected)
        {
            throw new PaymentException(409, "AuthorizationNotRenewable",
                $"PayPal authorization {authorizationId} can no longer be renewed ({ex.Message}); cancel the order or collect a new payment.");
        }
    }

    private Task<PayPalCaptureResult> CaptureAsync(
        Order order,
        string authorizationId,
        decimal total,
        string currency,
        CancellationToken cancellationToken)
    {
        return _gateway.CaptureAuthorizationAsync(
            order.PayPalOrderId ?? string.Empty,
            authorizationId,
            total,
            currency,
            $"eshop-invoice-{order.Id}-{OrderReference(order)}",
            $"eshop-{OrderReference(order)}-capture",
            cancellationToken);
    }

    private static string OrderReference(Order order)
    {
        return string.IsNullOrWhiteSpace(order.PaymentReference) ? order.Id.ToString(CultureInfo.InvariantCulture) : order.PaymentReference;
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Refunds)
            .FirstOrDefaultAsync(order => order.Id == orderId, cancellationToken);
    }

    private async Task<Order?> ReloadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        _context.ChangeTracker.Clear();
        return await LoadOrderAsync(orderId, cancellationToken);
    }

    private async Task<PaymentOperationClaim?> TryClaimAsync(string key, string operation, int orderId, CancellationToken cancellationToken)
    {
        var claim = new PaymentOperationClaim
        {
            Key = key,
            Operation = operation,
            OrderId = orderId,
            CreatedAt = DateTimeOffset.UtcNow,
            Completed = false
        };

        try
        {
            _context.PaymentOperationClaims.Add(claim);
            await _context.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (DbUpdateException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            return null;
        }
        catch (InvalidOperationException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            return null;
        }
        catch (ArgumentException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            return null;
        }
    }

    private async Task ReleaseClaimAsync(PaymentOperationClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            var tracked = _context.PaymentOperationClaims.Local.FirstOrDefault(c => c.Key == claim.Key) ?? claim;
            _context.PaymentOperationClaims.Remove(tracked);
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            try
            {
                _context.Entry(claim).State = EntityState.Detached;
            }
            catch
            {
            }
        }
    }

    private OrderResponseDto MapOrder(Order order)
    {
        var currency = order.PaymentCurrency ?? _options.CurrencyCode;
        var captured = order.CapturedAmount ?? 0m;
        var refundable = order.CapturedAmount.HasValue ? Math.Max(0m, RoundMoney(captured - order.RefundedAmount)) : 0m;
        return new OrderResponseDto
        {
            OrderId = order.Id,
            Total = RoundMoney(order.Total()),
            Currency = currency,
            OrderDate = order.OrderDate,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfillmentStatus = order.FulfillmentStatus.ToString(),
            ShippingStreet = order.ShipToAddress?.Street,
            ShippingCity = order.ShipToAddress?.City,
            ShippingState = order.ShipToAddress?.State,
            ShippingCountry = order.ShipToAddress?.Country,
            ShippingZipCode = order.ShipToAddress?.ZipCode,
            Payment = new PaymentDetailsDto
            {
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.PayPalAuthorizationId,
                AuthorizationStatus = order.AuthorizationStatus,
                AuthorizationExpiresAt = order.AuthorizationExpiresAt,
                CaptureId = order.PayPalCaptureId,
                CaptureStatus = order.CaptureStatus,
                CapturedAmount = order.CapturedAmount,
                PayPalFee = order.PayPalFee,
                NetAmount = order.NetAmount,
                RefundedAmount = order.RefundedAmount,
                RefundableAmount = refundable,
                PaidAt = order.PaidAt,
                FulfilledAt = order.FulfilledAt,
                CancelledAt = order.CancelledAt,
                Refunds = order.Refunds.Select(refund => new PaymentRefundDto
                {
                    RefundId = refund.PayPalRefundId,
                    Amount = refund.Amount,
                    Currency = refund.Currency,
                    Status = refund.Status,
                    IdempotencyKey = refund.IdempotencyKey,
                    CreatedAt = refund.CreatedAt,
                    PayPalFee = refund.PayPalFee,
                    NetAmount = refund.NetAmount
                }).ToList()
            },
            Items = order.OrderItems.Select(item => new OrderItemDto
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                UnitPrice = item.UnitPrice,
                Quantity = item.Units,
                LineTotal = RoundMoney(item.UnitPrice * item.Units)
            }).ToList()
        };
    }

    private RefundOrderResponse MapRefundResponse(Order order, OrderRefund refund)
    {
        var captured = order.CapturedAmount ?? 0m;
        var refundable = Math.Max(0m, RoundMoney(captured - order.RefundedAmount));
        return new RefundOrderResponse
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = refundable,
            PaymentStatus = order.PaymentStatus.ToString(),
            PayPalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount,
            IdempotencyKey = refund.IdempotencyKey
        };
    }

    private static PaymentMethodDto MapPaymentMethod(PaymentMethod method)
    {
        return new PaymentMethodDto
        {
            PaymentMethodId = method.Id,
            Last4 = method.Last4,
            Brand = method.Brand,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            Alias = method.Alias,
            CreatedAt = method.CreatedAt
        };
    }

    private static Address MapShippingAddress(ShippingAddressRequest? request)
    {
        if (request is null)
        {
            return new Address("Not provided", "Not provided", string.Empty, "US", "00000");
        }

        return new Address(
            string.IsNullOrWhiteSpace(request.Street) ? "Not provided" : request.Street.Trim(),
            string.IsNullOrWhiteSpace(request.City) ? "Not provided" : request.City.Trim(),
            request.State?.Trim() ?? string.Empty,
            string.IsNullOrWhiteSpace(request.Country) ? "US" : request.Country.Trim(),
            string.IsNullOrWhiteSpace(request.ZipCode) ? "00000" : request.ZipCode.Trim());
    }

    private static void ValidateCardExpiry(string expiry)
    {
        var parts = expiry.Split('-');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var year) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var month))
        {
            throw new PaymentException(400, "InvalidCardExpiry", "Card expiry must be in YYYY-MM format.");
        }

        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw new PaymentException(400, "ExpiredCard", "Card expiry must be in the future.");
        }
    }

    private static bool IsTerminalAuthorizationStatus(string? status)
    {
        return string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthorizationStale(PayPalAuthorizationResult authorization)
    {
        return authorization.ExpiresAt.HasValue && authorization.ExpiresAt.Value <= DateTimeOffset.UtcNow;
    }

    private static bool IsAuthorizationExpiredError(PayPalGatewayException ex)
    {
        var text = $"{ex.ProviderErrorName} {ex.Message}";
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("authorization", StringComparison.OrdinalIgnoreCase) && text.Contains("no longer", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeCustomerId(string buyerId)
    {
        return Sha256Hex(buyerId)[..32];
    }

    private static string Sha256Hex(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static decimal RoundMoney(decimal value)
    {
        return decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    private static (int? OrderId, string? Reason) MatchTransactionToOrder(
        PayPalTransaction transaction,
        IReadOnlyDictionary<int, Order> ordersById,
        IReadOnlyList<Order> allOrders)
    {
        var fromCustom = ParseOrderReference(transaction.CustomField, "eshop-order-");
        if (fromCustom.OrderId.HasValue &&
            ordersById.TryGetValue(fromCustom.OrderId.Value, out var customOrder) &&
            (string.IsNullOrWhiteSpace(fromCustom.Reference) || string.Equals(customOrder.PaymentReference, fromCustom.Reference, StringComparison.OrdinalIgnoreCase)))
        {
            return (customOrder.Id, "custom_field");
        }

        var fromInvoice = ParseOrderReference(transaction.InvoiceId, "eshop-invoice-");
        if (fromInvoice.OrderId.HasValue &&
            ordersById.TryGetValue(fromInvoice.OrderId.Value, out var invoiceOrder) &&
            (string.IsNullOrWhiteSpace(fromInvoice.Reference) || string.Equals(invoiceOrder.PaymentReference, fromInvoice.Reference, StringComparison.OrdinalIgnoreCase)))
        {
            return (invoiceOrder.Id, "invoice_id");
        }

        foreach (var order in allOrders)
        {
            if (string.Equals(order.PayPalOrderId, transaction.TransactionId, StringComparison.Ordinal) ||
                string.Equals(order.PayPalOrderId, transaction.PayPalReferenceId, StringComparison.Ordinal) ||
                string.Equals(order.PayPalAuthorizationId, transaction.TransactionId, StringComparison.Ordinal) ||
                string.Equals(order.PayPalAuthorizationId, transaction.PayPalReferenceId, StringComparison.Ordinal) ||
                string.Equals(order.PayPalCaptureId, transaction.TransactionId, StringComparison.Ordinal) ||
                string.Equals(order.PayPalCaptureId, transaction.PayPalReferenceId, StringComparison.Ordinal) ||
                order.Refunds.Any(refund =>
                    string.Equals(refund.PayPalRefundId, transaction.TransactionId, StringComparison.Ordinal) ||
                    string.Equals(refund.PayPalRefundId, transaction.PayPalReferenceId, StringComparison.Ordinal)))
            {
                return (order.Id, "paypal_id");
            }
        }

        return (null, null);
    }

    private static (int? OrderId, string? Reference) ParseOrderReference(string? value, string prefix)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return (null, null);
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = trimmed[prefix.Length..];
            var digits = new string(rest.TakeWhile(char.IsDigit).ToArray());
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                return (null, null);
            }

            var remainder = rest[digits.Length..].TrimStart('-');
            if (string.IsNullOrWhiteSpace(remainder))
            {
                return (id, null);
            }

            var reference = remainder.Split('-', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return (id, reference);
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var plainId)
            ? (plainId, null)
            : (null, null);
    }

    private static bool IsOrderInRange(Order order, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        bool InRange(DateTimeOffset? value) => value.HasValue && value.Value >= fromUtc && value.Value <= toUtc;

        return InRange(order.OrderDate) ||
            InRange(order.PaidAt) ||
            InRange(order.FulfilledAt) ||
            InRange(order.CancelledAt) ||
            order.Refunds.Any(refund => refund.CreatedAt >= fromUtc && refund.CreatedAt <= toUtc);
    }
}
