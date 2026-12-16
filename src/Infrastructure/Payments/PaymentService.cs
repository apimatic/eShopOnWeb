using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public PaymentService(CatalogContext context, IPayPalClient payPalClient,
        IOptions<PayPalOptions> options, ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _options = options.Value;
        _logger = logger;
    }

    private SemaphoreSlim GetLock(string key) => _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    private string GetCurrency()
    {
        if (string.IsNullOrWhiteSpace(_options.Currency))
        {
            throw new PaymentOperationException("PayPal:Currency is not configured.", 500, "CONFIGURATION_ERROR");
        }

        return _options.Currency.Trim().ToUpperInvariant();
    }

    private static decimal NormalizeAmount(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    public async Task<OrderWithPayment> CreateOrderAsync(string ownerId, IReadOnlyList<OrderItemInput> items,
        ShippingAddressInput? shippingAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException("Caller identity is required.", 401, "UNAUTHENTICATED");
        }

        if (items == null || items.Count == 0)
        {
            throw new PaymentOperationException("At least one catalog item is required.", 400, "INVALID_ORDER");
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException("Every item quantity must be greater than zero.", 400, "INVALID_QUANTITY");
        }

        if (items.Any(i => i.CatalogItemId <= 0))
        {
            throw new PaymentOperationException("Every catalog item id must be greater than zero.", 400, "INVALID_CATALOG_ITEM");
        }

        var groupedItems = items
            .GroupBy(i => i.CatalogItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalogItemIds = groupedItems.Keys.ToList();

        var catalogItems = await _context.CatalogItems
            .Where(c => catalogItemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var missingIds = catalogItemIds.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentOperationException(
                $"Catalog item(s) not found: {string.Join(", ", missingIds)}.", 404, "CATALOG_ITEM_NOT_FOUND");
        }

        var orderItems = new List<OrderItem>();
        foreach (var entry in groupedItems)
        {
            var catalogItem = catalogItems.First(c => c.Id == entry.Key);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/default.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, entry.Value));
        }

        var address = BuildOrderAddress(shippingAddress);
        var order = new Order(ownerId, address, orderItems);
        await _context.Orders.AddAsync(order, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        var payment = new Payment(order.Id, ownerId, NormalizeAmount(order.Total()), GetCurrency());
        await _context.Payments.AddAsync(payment, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        return new OrderWithPayment { Order = order, Payment = payment };
    }

    public async Task<Payment> PayOrderAsync(string ownerId, int orderId, PaymentCardInput? card,
        int? paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException("Caller identity is required.", 401, "UNAUTHENTICATED");
        }

        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order == null || !string.Equals(order.BuyerId, ownerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            var payment = await _context.Payments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment == null)
            {
                payment = new Payment(order.Id, ownerId, NormalizeAmount(order.Total()), GetCurrency());
                await _context.Payments.AddAsync(payment, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
            }

            if (payment.Status is PaymentState.Authorized or PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded)
            {
                return payment;
            }

            if (payment.Status == PaymentState.Cancelled || order.FulfilmentStatus == FulfilmentState.Cancelled)
            {
                throw new PaymentOperationException("A cancelled order cannot be paid.", 409, "ORDER_CANCELLED");
            }

            if (paymentMethodId.HasValue && card != null)
            {
                throw new PaymentOperationException("Provide either card details or paymentMethodId, not both.", 400, "AMBIGUOUS_PAYMENT_SOURCE");
            }

            if (!paymentMethodId.HasValue && card == null)
            {
                throw new PaymentOperationException("Card details or paymentMethodId is required.", 400, "PAYMENT_SOURCE_REQUIRED");
            }

            int? savedPaymentMethodId = null;
            string? vaultId = null;
            PayPalCardDetails? cardDetails = null;

            if (paymentMethodId.HasValue)
            {
                var savedCard = await _context.PaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == paymentMethodId.Value && m.OwnerId == ownerId, cancellationToken);
                if (savedCard == null || string.IsNullOrWhiteSpace(savedCard.CardId))
                {
                    throw new PaymentOperationException("Saved payment method not found.", 404, "PAYMENT_METHOD_NOT_FOUND");
                }

                savedPaymentMethodId = savedCard.Id;
                vaultId = savedCard.CardId;
            }
            else
            {
                cardDetails = BuildCardDetails(card!, order.ShipToAddress);
            }

            var amount = NormalizeAmount(payment.Amount);
            var request = new PayPalAuthorizeRequest
            {
                Amount = amount,
                Currency = payment.Currency,
                ReferenceId = order.Id.ToString(CultureInfo.InvariantCulture),
                CustomId = payment.PaymentReference,
                InvoiceId = payment.PaymentReference,
                Card = cardDetails,
                VaultId = vaultId
            };

            PayPalAuthorizationResult result;
            try
            {
                result = await _payPalClient.AuthorizeAsync(request,
                    $"eshop-{payment.PaymentReference}-authorize", cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalException(ex, "authorize the payment");
            }

            payment.MarkAuthorized(result.PayPalOrderId, result.AuthorizationId, result.AuthorizationStatus,
                result.ExpiresAt, savedPaymentMethodId);
            order.MarkAuthorized();
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Authorized order {OrderId} with PayPal authorization {AuthorizationId} for {Amount} {Currency}.",
                order.Id, result.AuthorizationId, amount, payment.Currency);
            return payment;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<Payment> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order == null)
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            var payment = await _context.Payments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment == null)
            {
                throw new PaymentOperationException("Payment not found for order.", 404, "PAYMENT_NOT_FOUND");
            }

            if (order.FulfilmentStatus == FulfilmentState.Fulfilled && !string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                return payment;
            }

            if (order.FulfilmentStatus == FulfilmentState.Cancelled || payment.Status == PaymentState.Cancelled)
            {
                throw new PaymentOperationException("A cancelled order cannot be fulfilled.", 409, "ORDER_CANCELLED");
            }

            if (payment.Status is PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded)
            {
                if (!string.IsNullOrWhiteSpace(payment.CaptureId))
                {
                    return payment;
                }
            }

            if (payment.Status != PaymentState.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new PaymentOperationException(
                    "Order has not been paid. Authorize payment before fulfilment.", 409, "ORDER_NOT_AUTHORIZED");
            }

            var authorizationId = payment.AuthorizationId!;
            var authorizationStatus = payment.AuthorizationStatus ?? "CREATED";
            var expiresAt = payment.AuthorizationExpiresAt;

            try
            {
                var details = await _payPalClient.GetAuthorizationAsync(authorizationId, cancellationToken);
                authorizationStatus = details.Status;
                expiresAt = details.ExpiresAt;
                payment.UpdateAuthorization(authorizationId, authorizationStatus, expiresAt);
            }
            catch (PayPalApiException)
            {
                // If the authorization cannot be fetched, try the capture/renewal path below.
            }

            if (IsAuthorizationStale(authorizationStatus, expiresAt))
            {
                (authorizationId, authorizationStatus, expiresAt) =
                    await RenewAuthorizationAsync(payment, authorizationId, cancellationToken);
            }

            PayPalCaptureResult capture;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(authorizationId,
                    NormalizeAmount(payment.Amount), payment.Currency,
                    $"eshop-{payment.PaymentReference}-capture-{authorizationId}", cancellationToken);
            }
            catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex))
            {
                (authorizationId, authorizationStatus, expiresAt) =
                    await RenewAuthorizationAsync(payment, authorizationId, cancellationToken);
                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(authorizationId,
                        NormalizeAmount(payment.Amount), payment.Currency,
                        $"eshop-{payment.PaymentReference}-capture-{authorizationId}", cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    throw TranslatePayPalException(retryEx, "capture the payment");
                }
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalException(ex, "capture the payment");
            }

            if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    $"PayPal capture returned status '{capture.Status}'; the order was not fulfilled.",
                    409, "CAPTURE_NOT_COMPLETED");
            }

            payment.MarkCaptured(capture.CaptureId, capture.Status,
                NormalizeAmount(capture.CapturedAmount), NormalizeAmount(capture.PayPalFee),
                NormalizeAmount(capture.NetAmount), capture.CapturedAt);
            order.MarkFulfilled();
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Captured order {OrderId} with PayPal capture {CaptureId} for {Amount} {Currency} (fee {Fee}, net {Net}).",
                order.Id, capture.CaptureId, payment.CapturedAmount, payment.Currency, payment.PayPalFee, payment.NetAmount);
            return payment;
        }
        finally
        {
            orderLock.Release();
        }
    }

    private async Task<(string AuthorizationId, string AuthorizationStatus, DateTimeOffset? ExpiresAt)>
        RenewAuthorizationAsync(Payment payment, string oldAuthorizationId, CancellationToken cancellationToken)
    {
        PayPalAuthorizationResult reauthorized;
        try
        {
            reauthorized = await _payPalClient.ReauthorizeAsync(oldAuthorizationId,
                NormalizeAmount(payment.Amount), payment.Currency,
                $"eshop-{payment.PaymentReference}-reauthorize-{oldAuthorizationId}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                $"The PayPal authorization for order {payment.OrderId} has expired and could not be renewed ({ex.Message}). " +
                "The shopper must pay again or the order must be cancelled.",
                409, "AUTHORIZATION_RENEWAL_FAILED");
        }

        var status = reauthorized.AuthorizationStatus;
        var expiresAt = reauthorized.ExpiresAt;
        if (expiresAt == null)
        {
            try
            {
                var details = await _payPalClient.GetAuthorizationAsync(reauthorized.AuthorizationId, cancellationToken);
                expiresAt = details.ExpiresAt;
                if (string.IsNullOrWhiteSpace(status))
                {
                    status = details.Status;
                }
            }
            catch (PayPalApiException)
            {
                // The renewed authorization id is still usable; expiry is refreshed on next inspection.
            }
        }

        payment.UpdateAuthorization(reauthorized.AuthorizationId, status, expiresAt);
        await _context.SaveChangesAsync(cancellationToken);
        return (reauthorized.AuthorizationId, status, expiresAt);
    }

    private static bool IsAuthorizationStale(string? authorizationStatus, DateTimeOffset? expiresAt)
    {
        if (string.Equals(authorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorizationStatus, "EXPIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return expiresAt.HasValue && expiresAt.Value <= DateTimeOffset.UtcNow;
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        var combined = $"{ex.ErrorName} {ex.Issue} {ex.Message}";
        return combined.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<Payment> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order == null)
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            var payment = await _context.Payments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment == null)
            {
                throw new PaymentOperationException("Payment not found for order.", 404, "PAYMENT_NOT_FOUND");
            }

            if (order.FulfilmentStatus == FulfilmentState.Fulfilled ||
                payment.Status is PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded)
            {
                throw new PaymentOperationException(
                    "Cannot cancel an order after payment has been captured. Refund the payment instead.",
                    409, "ORDER_ALREADY_CAPTURED");
            }

            if (order.FulfilmentStatus == FulfilmentState.Cancelled || payment.Status == PaymentState.Cancelled)
            {
                return payment;
            }

            if (payment.Status == PaymentState.Authorized && !string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(payment.AuthorizationId,
                        $"eshop-{payment.PaymentReference}-void-{payment.AuthorizationId}", cancellationToken);
                }
                catch (PayPalApiException ex) when (
                    (ex.ErrorName ?? string.Empty).Contains("CAPTURED", StringComparison.OrdinalIgnoreCase) ||
                    (ex.Issue ?? string.Empty).Contains("CAPTURED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentOperationException(
                        "PayPal reports the authorization has already been captured; the order cannot be cancelled. Fulfil or refund it instead.",
                        409, "AUTHORIZATION_ALREADY_CAPTURED");
                }
                catch (PayPalApiException ex)
                {
                    throw TranslatePayPalException(ex, "void the authorization");
                }
            }

            payment.MarkCancelled();
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Cancelled order {OrderId} and released any PayPal authorization.", order.Id);
            return payment;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<PaymentRefund> RefundOrderAsync(string ownerId, int orderId, decimal? amount,
        string idempotencyKey, string? note, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException("Caller identity is required.", 401, "UNAUTHENTICATED");
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException("idempotencyKey is required.", 400, "IDEMPOTENCY_KEY_REQUIRED");
        }

        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order == null || !string.Equals(order.BuyerId, ownerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            var payment = await _context.Payments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment == null)
            {
                throw new PaymentOperationException("Payment not found for order.", 404, "PAYMENT_NOT_FOUND");
            }

            var existingRefund = payment.FindRefundByKey(idempotencyKey);
            if (existingRefund != null)
            {
                return existingRefund;
            }

            if (payment.Status is not (PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded) ||
                string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                throw new PaymentOperationException(
                    "Only captured payments can be refunded. Fulfil the order before refunding.",
                    409, "PAYMENT_NOT_CAPTURED");
            }

            var capturedAmount = NormalizeAmount(payment.CapturedAmount ?? 0m);
            var alreadyRefunded = NormalizeAmount(payment.RefundedAmount);
            var remaining = NormalizeAmount(capturedAmount - alreadyRefunded);
            if (remaining <= 0)
            {
                throw new PaymentOperationException("The payment has already been fully refunded.", 409, "ALREADY_FULLY_REFUNDED");
            }

            var refundAmount = amount.HasValue ? NormalizeAmount(amount.Value) : remaining;
            if (refundAmount <= 0)
            {
                throw new PaymentOperationException("Refund amount must be greater than zero.", 400, "INVALID_REFUND_AMOUNT");
            }

            if (refundAmount > remaining)
            {
                throw new PaymentOperationException(
                    $"Refund amount {refundAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount of " +
                    $"{remaining.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency}.",
                    409, "REFUND_EXCEEDS_CAPTURED_AMOUNT");
            }

            PayPalRefundResult result;
            try
            {
                result = await _payPalClient.RefundCaptureAsync(payment.CaptureId!, refundAmount, payment.Currency,
                    BuildPayPalRefundKey(payment.PaymentReference, idempotencyKey), note,
                    payment.PaymentReference, payment.PaymentReference, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalException(ex, "refund the payment");
            }

            var recordedAmount = result.Amount > 0 ? NormalizeAmount(result.Amount) : refundAmount;
            if (recordedAmount > remaining)
            {
                recordedAmount = remaining;
            }

            var refund = payment.AddRefund(idempotencyKey, result.RefundId, recordedAmount, result.Status, note,
                DateTimeOffset.UtcNow);
            order.MarkRefundedState(payment.Status == PaymentState.Refunded);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Refunded order {OrderId} via PayPal refund {RefundId} for {Amount} {Currency}.",
                order.Id, result.RefundId, recordedAmount, payment.Currency);
            return refund;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<IReadOnlyList<OrderWithPayment>> GetOrdersAsync(string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException("Caller identity is required.", 401, "UNAUTHENTICATED");
        }

        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.BuyerId == ownerId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.Payments
            .Include(p => p.Refunds)
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken);
        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);

        return orders
            .Select(o => new OrderWithPayment
            {
                Order = o,
                Payment = paymentsByOrder.TryGetValue(o.Id, out var payment) ? payment : null
            })
            .ToList();
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(string ownerId, PaymentCardInput card, string? alias,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException("Caller identity is required.", 401, "UNAUTHENTICATED");
        }

        var cardDetails = BuildCardDetails(card, null);
        PayPalPaymentTokenResult token;
        try
        {
            token = await _payPalClient.CreatePaymentTokenAsync(cardDetails, BuildMerchantCustomerId(ownerId),
                $"eshop-card-{Guid.NewGuid():N}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw TranslatePayPalException(ex, "save the card");
        }

        var last4 = token.Last4;
        if (string.IsNullOrWhiteSpace(last4) && cardDetails.Number.Length >= 4)
        {
            last4 = cardDetails.Number[^4..];
        }

        var brand = string.IsNullOrWhiteSpace(token.Brand) ? "UNKNOWN" : token.Brand;
        var expiry = string.IsNullOrWhiteSpace(token.Expiry) ? cardDetails.Expiry : token.Expiry;
        var paymentMethod = new PaymentMethod(ownerId, token.TokenId, brand, last4, expiry, alias);
        await _context.PaymentMethods.AddAsync(paymentMethod, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Saved PayPal card token {PaymentMethodId} ({Brand} ending {Last4}) for shopper.",
            paymentMethod.Id, brand, last4);
        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException("Caller identity is required.", 401, "UNAUTHENTICATED");
        }

        return await _context.PaymentMethods
            .Where(m => m.OwnerId == ownerId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(string ownerId, int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException("Caller identity is required.", 401, "UNAUTHENTICATED");
        }

        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == ownerId, cancellationToken);
        if (paymentMethod == null)
        {
            throw new PaymentOperationException("Saved payment method not found.", 404, "PAYMENT_METHOD_NOT_FOUND");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPalClient.DeletePaymentTokenAsync(paymentMethod.CardId,
                    $"eshop-card-delete-{paymentMethod.Id}", cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalException(ex, "delete the saved card");
            }
        }

        _context.PaymentMethods.Remove(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted saved payment method {PaymentMethodId}.", paymentMethodId);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            throw new PaymentOperationException("The 'to' date-time must be after the 'from' date-time.", 400, "INVALID_DATE_RANGE");
        }

        IReadOnlyList<PayPalTransaction> transactions;
        try
        {
            transactions = await _payPalClient.ListTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw TranslatePayPalException(ex, "retrieve transactions for reconciliation");
        }

        var orders = await _context.Orders.ToListAsync(cancellationToken);
        var payments = await _context.Payments
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);
        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);

        var report = new ReconciliationReport
        {
            From = from,
            To = to,
            PayPalTransactionCount = transactions.Count
        };

        var matchesByOrder = new Dictionary<int, ReconciliationMatch>();

        foreach (var transaction in transactions)
        {
            var item = new ReconciliationTransaction
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                PayPalReferenceIdType = transaction.PayPalReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                FeeAmount = transaction.FeeAmount,
                Currency = transaction.Currency,
                InitiationDate = transaction.InitiationDate,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                Subject = transaction.Subject
            };

            var matchedOrderId = MatchTransactionToOrder(transaction, orders, paymentsByOrder);
            item.MatchedOrderId = matchedOrderId;
            report.Transactions.Add(item);

            if (matchedOrderId.HasValue)
            {
                if (!matchesByOrder.TryGetValue(matchedOrderId.Value, out var match))
                {
                    match = new ReconciliationMatch
                    {
                        OrderId = matchedOrderId.Value,
                        CaptureId = paymentsByOrder.TryGetValue(matchedOrderId.Value, out var matchedPayment)
                            ? matchedPayment.CaptureId
                            : null
                    };
                    matchesByOrder[matchedOrderId.Value] = match;
                }

                match.TransactionIds.Add(transaction.TransactionId);
            }
            else
            {
                report.PayPalOnly.Add(item);
            }
        }

        var relevantOrders = orders
            .Where(o => IsOrderRelevant(o, paymentsByOrder.TryGetValue(o.Id, out var p) ? p : null, from, to))
            .OrderBy(o => o.Id)
            .ToList();

        foreach (var order in relevantOrders)
        {
            paymentsByOrder.TryGetValue(order.Id, out var payment);
            var orderReport = new ReconciliationOrder
            {
                OrderId = order.Id,
                OwnerId = order.BuyerId,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = payment?.Currency ?? GetCurrencyOrEmpty(),
                PaymentStatus = (payment?.Status ?? order.PaymentStatus).ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                RefundIds = payment?.Refunds.Select(r => r.PayPalRefundId).ToList() ?? new List<string>()
            };

            if (matchesByOrder.TryGetValue(order.Id, out var match))
            {
                orderReport.MatchedTransactionIds.AddRange(match.TransactionIds);
            }

            report.EshopOrders.Add(orderReport);

            if (!orderReport.Matched && payment != null &&
                payment.Status is PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded)
            {
                report.EshopOnly.Add(orderReport);
            }
        }

        report.Matches = matchesByOrder.Values
            .OrderBy(m => m.OrderId)
            .ToList();
        report.EshopOrderCount = report.EshopOrders.Count;
        return report;
    }

    private string GetCurrencyOrEmpty()
    {
        return string.IsNullOrWhiteSpace(_options.Currency) ? string.Empty : _options.Currency.Trim().ToUpperInvariant();
    }

    private static bool IsOrderRelevant(Order order, Payment? payment, DateTimeOffset from, DateTimeOffset to)
    {
        if (order.OrderDate >= from && order.OrderDate <= to)
        {
            return true;
        }

        if (payment == null)
        {
            return false;
        }

        return InRange(payment.AuthorizedAt, from, to) ||
               InRange(payment.CapturedAt, from, to) ||
               InRange(payment.CancelledAt, from, to) ||
               payment.Refunds.Any(r => InRange(r.CreatedAt, from, to));
    }

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value >= from && value.Value <= to;
    }

    private static int? MatchTransactionToOrder(PayPalTransaction transaction, List<Order> orders,
        Dictionary<int, Payment> paymentsByOrder)
    {
        foreach (var entry in paymentsByOrder)
        {
            var payment = entry.Value;
            if (MatchesMarker(transaction.CustomField, payment.PaymentReference) ||
                MatchesMarker(transaction.InvoiceId, payment.PaymentReference))
            {
                return entry.Key;
            }

            if (MatchesPayPalId(transaction.TransactionId, payment) ||
                MatchesPayPalId(transaction.PayPalReferenceId, payment))
            {
                return entry.Key;
            }
        }

        return null;
    }

    private static bool MatchesMarker(string? marker, string paymentReference)
    {
        if (string.IsNullOrWhiteSpace(marker) || string.IsNullOrWhiteSpace(paymentReference))
        {
            return false;
        }

        return marker.Equals(paymentReference, StringComparison.OrdinalIgnoreCase) ||
               marker.StartsWith(paymentReference, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesPayPalId(string? transactionId, Payment payment)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return false;
        }

        return string.Equals(transactionId, payment.PayPalOrderId, StringComparison.Ordinal) ||
               string.Equals(transactionId, payment.AuthorizationId, StringComparison.Ordinal) ||
               string.Equals(transactionId, payment.CaptureId, StringComparison.Ordinal) ||
               payment.Refunds.Any(r => string.Equals(transactionId, r.PayPalRefundId, StringComparison.Ordinal));
    }

    private static string BuildPayPalRefundKey(string paymentReference, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{paymentReference}:{idempotencyKey}"));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"eshop-refund-{hex[..32]}";
    }

    private static string BuildMerchantCustomerId(string ownerId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(ownerId));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"eshop-{hex[..32]}";
    }

    private static Address BuildOrderAddress(ShippingAddressInput? input)
    {
        return new Address(
            FirstNonEmpty(input?.Street, "Not provided"),
            FirstNonEmpty(input?.City, "Not provided"),
            FirstNonEmpty(input?.State, "Not provided"),
            FirstNonEmpty(input?.Country, "US"),
            FirstNonEmpty(input?.ZipCode, "00000"));
    }

    private static PayPalCardDetails BuildCardDetails(PaymentCardInput card, Address? fallbackAddress)
    {
        if (card == null)
        {
            throw new PaymentOperationException("Card details are required.", 400, "CARD_REQUIRED");
        }

        var number = new string(card.Number.Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException("Card number is invalid.", 400, "INVALID_CARD_NUMBER");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        var securityCode = new string(card.SecurityCode.Where(char.IsDigit).ToArray());
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException("Card security code is invalid.", 400, "INVALID_CARD_SECURITY_CODE");
        }

        var name = string.IsNullOrWhiteSpace(card.Name) ? "Cardholder" : card.Name.Trim();
        PayPalAddress? billingAddress = null;
        if (card.BillingAddress != null)
        {
            billingAddress = new PayPalAddress
            {
                AddressLine1 = FirstNonEmpty(card.BillingAddress.Street, fallbackAddress?.Street, "2211 N First Street"),
                AddressLine2 = null,
                City = FirstNonEmpty(card.BillingAddress.City, fallbackAddress?.City, "San Jose"),
                State = FirstNonEmpty(card.BillingAddress.State, fallbackAddress?.State, "CA"),
                PostalCode = FirstNonEmpty(card.BillingAddress.ZipCode, fallbackAddress?.ZipCode, "95131"),
                CountryCode = NormalizeCountryCode(FirstNonEmpty(card.BillingAddress.Country, fallbackAddress?.Country, "US"))
            };
        }
        else if (fallbackAddress != null)
        {
            billingAddress = new PayPalAddress
            {
                AddressLine1 = FirstNonEmpty(fallbackAddress.Street, "2211 N First Street"),
                City = FirstNonEmpty(fallbackAddress.City, "San Jose"),
                State = FirstNonEmpty(fallbackAddress.State, "CA"),
                PostalCode = FirstNonEmpty(fallbackAddress.ZipCode, "95131"),
                CountryCode = NormalizeCountryCode(fallbackAddress.Country)
            };
        }

        return new PayPalCardDetails
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = billingAddress
        };
    }

    private static string NormalizeExpiry(string expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new PaymentOperationException("Card expiry is required.", 400, "INVALID_CARD_EXPIRY");
        }

        var value = expiry.Trim();
        if (value.Length == 7 && value[4] == '-')
        {
            if (!int.TryParse(value[..4], out var year) || !int.TryParse(value[5..], out var month) ||
                month < 1 || month > 12 || year < 2000)
            {
                throw new PaymentOperationException("Card expiry must be in YYYY-MM format.", 400, "INVALID_CARD_EXPIRY");
            }

            return $"{year:0000}-{month:00}";
        }

        var parts = value.Split('/');
        if (parts.Length == 2 && int.TryParse(parts[0], out var parsedMonth) && int.TryParse(parts[1], out var parsedYear))
        {
            if (parsedMonth < 1 || parsedMonth > 12)
            {
                throw new PaymentOperationException("Card expiry month is invalid.", 400, "INVALID_CARD_EXPIRY");
            }

            if (parsedYear < 100)
            {
                parsedYear += 2000;
            }

            if (parsedYear < 2000)
            {
                throw new PaymentOperationException("Card expiry year is invalid.", 400, "INVALID_CARD_EXPIRY");
            }

            return $"{parsedYear:0000}-{parsedMonth:00}";
        }

        throw new PaymentOperationException("Card expiry must be in YYYY-MM or MM/YYYY format.", 400, "INVALID_CARD_EXPIRY");
    }

    private static string NormalizeCountryCode(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return "US";
        }

        var value = country.Trim();
        if (value.Length == 2)
        {
            return value.ToUpperInvariant();
        }

        if (value.Contains("United States", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("USA", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("US", StringComparison.OrdinalIgnoreCase))
        {
            return "US";
        }

        return "US";
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static PaymentOperationException TranslatePayPalException(PayPalApiException ex, string action)
    {
        if (ex.RequiresPayerAction)
        {
            return new PaymentOperationException(
                $"PayPal requires shopper approval in a browser to {action}, which is not supported by this API.",
                422, "PAYER_ACTION_REQUIRED");
        }

        var statusCode = ex.HttpStatusCode switch
        {
            400 or 422 => 422,
            409 => 409,
            _ => 502
        };
        var code = ex.ErrorName ?? ex.Issue ?? "PAYPAL_ERROR";
        return new PaymentOperationException($"PayPal failed to {action}: {ex.Message}", statusCode, code);
    }
}
