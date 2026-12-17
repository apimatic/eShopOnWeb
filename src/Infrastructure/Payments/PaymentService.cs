using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _db;
    private readonly PayPalClient _payPal;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext db,
        PayPalClient payPal,
        IOptions<PayPalOptions> options,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _options = options.Value;
        _logger = logger;
    }

    private IQueryable<Order> OrdersWithDetails()
        => _db.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.Payment)
            .ThenInclude(p => p!.Refunds);

    private static SemaphoreSlim LockFor(int orderId) => OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        Address shippingAddress,
        IReadOnlyList<(int CatalogItemId, int Quantity)> requestedItems,
        CancellationToken cancellationToken = default)
    {
        if (requestedItems.Count == 0)
        {
            throw new PaymentOperationException(400, "EMPTY_ORDER", "An order must contain at least one catalog item.");
        }

        if (requestedItems.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "INVALID_QUANTITY", "Every order item quantity must be greater than zero.");
        }

        var grouped = requestedItems
            .GroupBy(i => i.CatalogItemId)
            .Select(g => (CatalogItemId: g.Key, Quantity: g.Sum(x => x.Quantity)))
            .ToList();

        var ids = grouped.Select(g => g.CatalogItemId).ToList();
        var catalogItems = await _db.CatalogItems
            .Where(c => ids.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(
                400,
                "CATALOG_ITEM_NOT_FOUND",
                $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in grouped)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, line.Quantity));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Created order {OrderId} for buyer {BuyerId}", order.Id, buyerId);
        return order;
    }

    public async Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        CardPaymentInput? cardInput,
        int? paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        var currency = _options.RequireCurrency();

        var orderLock = LockFor(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            if (order.Status == OrderStatus.Cancelled || order.Payment?.Status == PaymentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "The order has been cancelled and cannot be paid.");
            }

            if (order.Payment is not null &&
                order.Payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured
                    or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return order;
            }

            if (order.Status == OrderStatus.Fulfilled)
            {
                return order;
            }

            if (cardInput is not null && paymentMethodId.HasValue)
            {
                throw new PaymentOperationException(400, "AMBIGUOUS_PAYMENT_SOURCE", "Provide either card details or paymentMethodId, not both.");
            }

            if (cardInput is null && !paymentMethodId.HasValue)
            {
                throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide card details or paymentMethodId.");
            }

            PayPalCardRequestDto payPalCard;
            if (paymentMethodId.HasValue)
            {
                var savedCard = await _db.PaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == paymentMethodId.Value && m.BuyerId == buyerId, cancellationToken);
                if (savedCard is null)
                {
                    throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
                }

                payPalCard = new PayPalCardRequestDto { VaultId = savedCard.ProviderTokenId };
            }
            else
            {
                var normalized = NormalizeCard(cardInput!);
                payPalCard = ToPayPalCard(normalized);
            }

            var referenceId = $"eshop-order-{order.Id}-{Guid.NewGuid():N}";
            var requestId = $"eshop-order-{order.Id}-auth-{Guid.NewGuid():N}";
            var total = MoneyFormat.Round(order.Total(), currency);
            if (total <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_ORDER_TOTAL", "Order total must be greater than zero.");
            }

            PayPalOrderDto? payPalOrder;
            try
            {
                payPalOrder = await _payPal.CreateOrderAuthorizeAsync(referenceId, total, currency, payPalCard, requestId, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "authorize payment", 422);
            }

            if (payPalOrder is null || string.IsNullOrWhiteSpace(payPalOrder.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return an order id while authorizing payment.");
            }

            if (IsPayerActionRequired(payPalOrder))
            {
                throw new PaymentOperationException(
                    422,
                    "PAYER_ACTION_REQUIRED",
                    "PayPal requires shopper approval in a browser to complete this card payment. Headless authorization cannot continue.");
            }

            var authorization = FindAuthorization(payPalOrder);
            if (authorization is null && payPalOrder.Links?.Any(l => string.Equals(l.Rel, "authorize", StringComparison.OrdinalIgnoreCase)) == true)
            {
                try
                {
                    payPalOrder = await _payPal.AuthorizeOrderAsync(payPalOrder.Id, requestId + "-2", cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, "authorize payment", 422);
                }

                if (IsPayerActionRequired(payPalOrder))
                {
                    throw new PaymentOperationException(
                        422,
                        "PAYER_ACTION_REQUIRED",
                        "PayPal requires shopper approval in a browser to complete this card payment. Headless authorization cannot continue.");
                }

                authorization = FindAuthorization(payPalOrder);
            }

            if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                throw new PaymentOperationException(
                    502,
                    "PAYPAL_AUTHORIZATION_MISSING",
                    $"PayPal returned order {payPalOrder.Id} without an authorization id (status: {payPalOrder.Status}).");
            }

            var expiresAt = MoneyFormat.ParseDate(authorization.ExpirationTime);
            var authorizedAt = MoneyFormat.ParseDate(authorization.CreateTime) ?? DateTimeOffset.UtcNow;
            var authorizedAmount = MoneyFormat.Round(
                authorization.Amount?.Value is not null ? MoneyFormat.Parse(authorization.Amount.Value) : total,
                currency);

            var payment = order.Payment;
            if (payment is null)
            {
                payment = new Payment(order.Id, currency);
                order.AttachPayment(payment);
            }

            payment.RecordAuthorization(
                referenceId,
                payPalOrder.Id,
                authorization.Id,
                authorization.Status ?? "CREATED",
                expiresAt,
                authorizedAt,
                authorizedAmount,
                currency);
            order.MarkAuthorized();

            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Authorized PayPal order {PayPalOrderId} authorization {AuthorizationId} for eShop order {OrderId} amount {Amount} {Currency}",
                payPalOrder.Id, authorization.Id, order.Id, authorizedAmount, currency);

            return order;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = LockFor(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            var payment = order.Payment;
            if (order.Status == OrderStatus.Cancelled || payment?.Status == PaymentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "The order has been cancelled and cannot be fulfilled.");
            }

            if (order.FulfilledAt.HasValue ||
                order.Status == OrderStatus.Fulfilled ||
                payment?.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return order;
            }

            if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED", "The order has not been authorized for payment. Pay for the order before fulfilling it.");
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? _options.RequireCurrency() : payment.Currency;
            var authorizationId = payment.AuthorizationId;

            PayPalAuthorizationDto current;
            try
            {
                current = await _payPal.GetAuthorizationAsync(authorizationId, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "read authorization", 422);
            }

            if (string.Equals(current.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(409, "AUTHORIZATION_VOIDED", $"Authorization {authorizationId} has been voided and cannot be captured. The shopper must create a new order and pay again.");
            }

            if (string.Equals(current.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(409, "AUTHORIZATION_DENIED", $"Authorization {authorizationId} was denied by PayPal and cannot be captured. The shopper must use another payment method.");
            }

            if (string.Equals(current.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                var recovered = await TryRecoverCaptureAsync(order, payment, cancellationToken);
                if (recovered is not null)
                {
                    return order;
                }

                throw new PaymentOperationException(409, "AUTHORIZATION_ALREADY_CAPTURED", $"Authorization {authorizationId} is already captured, but the capture details could not be recovered from PayPal.");
            }

            if (string.Equals(current.Status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(409, "AUTHORIZATION_PARTIALLY_CAPTURED", $"Authorization {authorizationId} has already been partially captured and cannot be fully captured for fulfilment.");
            }

            var renewed = false;
            if (IsAuthorizationStale(current, payment.AuthorizedAt))
            {
                var renewResult = await TryRenewAuthorizationAsync(order, payment, authorizationId, currency, cancellationToken);
                if (renewResult.Renewed)
                {
                    authorizationId = renewResult.AuthorizationId;
                    renewed = true;
                }
                else if (!renewResult.TooSoon)
                {
                    throw renewResult.Exception!;
                }
            }

            PayPalCaptureDto? capture = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    capture = await _payPal.CaptureAuthorizationAsync(
                        authorizationId,
                        payment.AuthorizedAmount,
                        currency,
                        $"eshop-order-{order.Id}-capture-{Guid.NewGuid():N}",
                        cancellationToken);
                    break;
                }
                catch (PayPalApiException ex) when (
                    ex.HasAnyIssue("AUTHORIZATION_EXPIRED", "AUTHORIZATION_EXPIRATION") && !renewed && attempt == 0)
                {
                    var renewResult = await TryRenewAuthorizationAsync(order, payment, authorizationId, currency, cancellationToken);
                    if (renewResult.Renewed)
                    {
                        authorizationId = renewResult.AuthorizationId;
                        renewed = true;
                        continue;
                    }

                    if (renewResult.Exception is not null)
                    {
                        throw renewResult.Exception;
                    }

                    throw MapPayPalException(ex, "capture payment", 422);
                }
                catch (PayPalApiException ex) when (ex.HasAnyIssue("AUTHORIZATION_EXPIRED", "AUTHORIZATION_EXPIRATION"))
                {
                    throw new PaymentOperationException(
                        409,
                        "AUTHORIZATION_CANNOT_BE_RENEWED",
                        $"Authorization {authorizationId} for order {order.Id} has expired and PayPal will not renew it. Cancel the order and have the shopper place a new order and pay again. PayPal: {Describe(ex)}",
                        CollectIssues(ex));
                }
                catch (PayPalApiException ex) when (ex.HasAnyIssue("AUTHORIZATION_VOIDED"))
                {
                    throw new PaymentOperationException(
                        409,
                        "AUTHORIZATION_VOIDED",
                        $"Authorization {authorizationId} has been voided and cannot be captured. The shopper must create a new order and pay again.",
                        CollectIssues(ex));
                }
                catch (PayPalApiException ex) when (ex.HasAnyIssue(
                    "AUTHORIZATION_ALREADY_CAPTURED", "PAYMENT_ALREADY_CAPTURED", "ORDER_ALREADY_CAPTURED", "CAPTURE_ALREADY_DONE"))
                {
                    var recovered = await TryRecoverCaptureAsync(order, payment, cancellationToken);
                    if (recovered is not null)
                    {
                        return order;
                    }

                    throw MapPayPalException(ex, "capture payment", 409);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, "capture payment", 422);
                }
            }

            if (capture is null || string.IsNullOrWhiteSpace(capture.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_CAPTURE_MISSING", "PayPal did not return a capture id.");
            }

            if (string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422, "CAPTURE_FAILED", $"PayPal could not capture the payment (status: {capture.Status}).");
            }

            var capturedAmount = MoneyFormat.Round(
                capture.Amount?.Value is not null ? MoneyFormat.Parse(capture.Amount.Value) : payment.AuthorizedAmount,
                currency);
            var fee = MoneyFormat.Round(
                capture.SellerReceivableBreakdown?.PayPalFee?.Value is not null
                    ? MoneyFormat.Parse(capture.SellerReceivableBreakdown.PayPalFee.Value)
                    : 0m,
                currency);
            var net = MoneyFormat.Round(
                capture.SellerReceivableBreakdown?.NetAmount?.Value is not null
                    ? MoneyFormat.Parse(capture.SellerReceivableBreakdown.NetAmount.Value)
                    : capturedAmount - fee,
                currency);

            payment.RecordCapture(capture.Id, capture.Status ?? "COMPLETED", capturedAmount, fee, net);
            order.MarkFulfilled();
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Captured authorization {AuthorizationId} as capture {CaptureId} for order {OrderId}: amount {Amount}, fee {Fee}, net {Net} {Currency}",
                authorizationId, capture.Id, order.Id, capturedAmount, fee, net, currency);

            return order;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = LockFor(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            var payment = order.Payment;
            if (order.Status == OrderStatus.Cancelled || payment?.Status == PaymentStatus.Cancelled)
            {
                return order;
            }

            if (order.FulfilledAt.HasValue ||
                order.Status == OrderStatus.Fulfilled ||
                payment?.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", "The order has already been fulfilled/captured and cannot be cancelled. Use the refunds endpoint instead.");
            }

            if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                payment?.RecordVoid();
                order.MarkCancelled();
                await _db.SaveChangesAsync(cancellationToken);
                return order;
            }

            try
            {
                await _payPal.VoidAuthorizationAsync(
                    payment.AuthorizationId,
                    $"eshop-order-{order.Id}-void-{Guid.NewGuid():N}",
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.HasAnyIssue("PREVIOUSLY_VOIDED", "AUTHORIZATION_VOIDED"))
            {
                // PayPal already voided it; treat cancel as idempotent success.
            }
            catch (PayPalApiException ex) when (ex.HasAnyIssue("AUTHORIZATION_CAPTURED", "AUTHORIZATION_ALREADY_CAPTURED", "CAPTURE_ALREADY_DONE"))
            {
                throw new PaymentOperationException(
                    409,
                    "ORDER_ALREADY_CAPTURED",
                    "The authorization has already been captured and cannot be voided. Use the refunds endpoint instead.",
                    CollectIssues(ex));
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "void authorization", 422);
            }

            payment.RecordVoid();
            order.MarkCancelled();
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Voided authorization {AuthorizationId} and cancelled order {OrderId}", payment.AuthorizationId, order.Id);
            return order;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<(Order Order, PaymentRefund Refund)> RefundOrderAsync(
        string buyerId,
        bool isAdmin,
        int orderId,
        decimal? amount,
        string? idempotencyKey,
        string? noteToPayer,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "An idempotencyKey is required for refunds.");
        }

        var orderLock = LockFor(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null || (!isAdmin && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)))
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            var payment = order.Payment;
            if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId) ||
                payment.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
            {
                throw new PaymentOperationException(409, "ORDER_NOT_CAPTURED", "Only a captured/fulfilled payment can be refunded.");
            }

            var existing = payment.FindRefundByKey(idempotencyKey.Trim());
            if (existing is not null)
            {
                return (order, existing);
            }

            var currency = payment.Currency;
            var remaining = MoneyFormat.Round(payment.CapturedAmount - payment.RefundedAmount, currency);
            if (remaining <= 0)
            {
                throw new PaymentOperationException(409, "CAPTURE_FULLY_REFUNDED", "The captured payment has already been fully refunded.");
            }

            decimal? refundAmount = null;
            if (amount.HasValue)
            {
                if (amount.Value <= 0)
                {
                    throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
                }

                var requested = MoneyFormat.Round(amount.Value, currency);
                if (requested > remaining)
                {
                    throw new PaymentOperationException(
                        409,
                        "REFUND_EXCEEDS_REMAINING",
                        $"Refund amount {requested:0.00} exceeds the remaining refundable amount {remaining:0.00} for this capture.");
                }

                refundAmount = requested;
            }
            else if (payment.RefundedAmount > 0)
            {
                refundAmount = remaining;
            }

            var key = idempotencyKey.Trim();
            var requestId = $"eshop-order-{order.Id}-refund-{Guid.NewGuid():N}";
            PayPalRefundDto payPalRefund;
            try
            {
                payPalRefund = await _payPal.RefundCaptureAsync(
                    payment.CaptureId,
                    refundAmount,
                    currency,
                    string.IsNullOrWhiteSpace(noteToPayer) ? null : noteToPayer,
                    requestId,
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.HasAnyIssue("CAPTURE_FULLY_REFUNDED"))
            {
                throw new PaymentOperationException(
                    409,
                    "CAPTURE_FULLY_REFUNDED",
                    "PayPal reports that the captured payment has already been fully refunded.",
                    CollectIssues(ex));
            }
            catch (PayPalApiException ex) when (ex.HasAnyIssue("REFUND_AMOUNT_EXCEEDS_CAPTURE", "REFUND_EXCEEDS_CAPTURE"))
            {
                throw new PaymentOperationException(
                    409,
                    "REFUND_EXCEEDS_REMAINING",
                    "PayPal rejected the refund because it exceeds the captured amount.",
                    CollectIssues(ex));
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "refund payment", 422);
            }

            var actualAmount = payPalRefund.Amount?.Value is not null
                ? MoneyFormat.Round(MoneyFormat.Parse(payPalRefund.Amount.Value), currency)
                : refundAmount ?? remaining;
            if (actualAmount <= 0)
            {
                actualAmount = refundAmount ?? remaining;
            }

            var refund = new PaymentRefund(
                payment.Id,
                payPalRefund.Id ?? string.Empty,
                key,
                actualAmount,
                currency,
                payPalRefund.Status ?? "COMPLETED");

            payment.RecordRefund(refund);
            order.MarkRefunded(payment.RefundedAmount, payment.CapturedAmount);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded {Amount} {Currency} on capture {CaptureId} for order {OrderId}; PayPal refund {RefundId}",
                actualAmount, currency, payment.CaptureId, order.Id, payPalRefund.Id);

            return (order, refund);
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<List<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        return await OrdersWithDetails()
            .AsNoTracking()
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string buyerId,
        CardPaymentInput cardInput,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeCard(cardInput);
        var customerId = ShortHash(buyerId, 22);
        var requestId = $"eshop-card-{Guid.NewGuid():N}";

        PayPalPaymentTokenDto token;
        try
        {
            token = await _payPal.CreatePaymentTokenAsync(customerId, ToPayPalCard(normalized), requestId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "save card", 422);
        }

        if (token is null || string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_TOKEN_MISSING", "PayPal did not return a saved payment token id.");
        }

        var card = token.PaymentSource?.Card;
        var lastDigits = !string.IsNullOrWhiteSpace(card?.LastDigits)
            ? card!.LastDigits!
            : normalized.Number[^4..];

        var method = new PaymentMethod(
            buyerId,
            token.Id,
            string.IsNullOrWhiteSpace(card?.Brand) ? "UNKNOWN" : card!.Brand!,
            lastDigits,
            string.IsNullOrWhiteSpace(card?.Expiry) ? normalized.Expiry : card!.Expiry!,
            string.IsNullOrWhiteSpace(card?.Name) ? normalized.Name : card!.Name!);

        _db.PaymentMethods.Add(method);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Saved PayPal payment token {PaymentTokenId} for buyer {BuyerId}", token.Id, buyerId);
        return method;
    }

    public async Task<List<PaymentMethod>> ListPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        return await _db.PaymentMethods
            .AsNoTracking()
            .Where(m => m.BuyerId == buyerId)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        var method = await _db.PaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);
        if (method is null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
        }

        try
        {
            await _payPal.DeletePaymentTokenAsync(method.ProviderTokenId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "delete saved card", 422);
        }

        _db.PaymentMethods.Remove(method);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted saved payment method {PaymentMethodId} for buyer {BuyerId}", paymentMethodId, buyerId);
    }

    public async Task<ReconciliationReport> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'from' date must not be later than the 'to' date.");
        }

        List<PayPalTransactionInfoDto> transactions;
        try
        {
            transactions = await _payPal.SearchTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "search transactions", 502);
        }

        var orders = await OrdersWithDetails()
            .AsNoTracking()
            .Where(o => o.OrderDate >= from && o.OrderDate <= to)
            .OrderBy(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var report = new ReconciliationReport
        {
            From = from,
            To = to
        };

        var transactionRows = transactions.Select(t => new ReconciliationTransaction
        {
            TransactionId = t.TransactionId,
            TransactionEventCode = t.TransactionEventCode,
            Status = t.TransactionStatus,
            InitiationDate = t.TransactionInitiationDate,
            UpdatedDate = t.TransactionUpdatedDate,
            Amount = MoneyFormat.Parse(t.TransactionAmount?.Value),
            Currency = t.TransactionAmount?.CurrencyCode,
            Fee = t.FeeAmount?.Value is not null ? MoneyFormat.Parse(t.FeeAmount.Value) : null,
            FeeCurrency = t.FeeAmount?.CurrencyCode,
            InvoiceId = t.InvoiceId,
            CustomField = t.CustomField,
            PayPalReferenceId = t.PayPalReferenceId,
            PayPalReferenceIdType = t.PayPalReferenceIdType,
            TransactionSubject = t.TransactionSubject
        }).ToList();

        var referenceMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            void AddRef(string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    referenceMap[value] = order.Id;
                }
            }

            AddRef(order.Payment?.ReferenceId);
            AddRef(order.Payment?.ProviderOrderId);
            AddRef(order.Payment?.AuthorizationId);
            AddRef(order.Payment?.CaptureId);
            if (order.Payment is not null)
            {
                foreach (var refund in order.Payment.Refunds)
                {
                    AddRef(refund.ProviderRefundId);
                }
            }
        }

        foreach (var row in transactionRows)
        {
            var candidates = new[] { row.TransactionId, row.PayPalReferenceId, row.InvoiceId, row.CustomField };
            int? matchedOrderId = null;
            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && referenceMap.TryGetValue(candidate, out var orderId))
                {
                    matchedOrderId = orderId;
                    break;
                }
            }

            row.MatchedOrderId = matchedOrderId;
            report.PayPalTransactions.Add(row);
            if (matchedOrderId.HasValue)
            {
                report.Matched.Add(new ReconciliationMatch
                {
                    OrderId = matchedOrderId.Value,
                    TransactionId = row.TransactionId,
                    TransactionEventCode = row.TransactionEventCode,
                    Status = row.Status,
                    Amount = row.Amount,
                    Currency = row.Currency
                });
            }
            else
            {
                report.PayPalOnly.Add(row);
            }
        }

        foreach (var order in orders)
        {
            var matchedTransactions = report.PayPalTransactions
                .Where(t => t.MatchedOrderId == order.Id)
                .ToList();

            var orderRow = new ReconciliationOrder
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                PaymentStatus = order.Payment?.Status.ToString(),
                ProviderOrderId = order.Payment?.ProviderOrderId,
                AuthorizationId = order.Payment?.AuthorizationId,
                CaptureId = order.Payment?.CaptureId,
                CapturedAmount = order.Payment?.CapturedAmount,
                RefundedAmount = order.Payment?.RefundedAmount,
                Currency = order.Payment?.Currency,
                OrderDate = order.OrderDate,
                MatchedTransactionIds = matchedTransactions
                    .Select(t => t.TransactionId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!)
                    .ToList()
            };

            report.EshopOrders.Add(orderRow);
            if (order.Payment is not null && matchedTransactions.Count == 0)
            {
                report.EshopOnly.Add(orderRow);
            }
        }

        report.PayPalTransactionCount = report.PayPalTransactions.Count;
        report.EshopOrderCount = report.EshopOrders.Count;
        report.MatchedCount = report.Matched.Count;
        return report;
    }

    private sealed record RenewResult(bool Renewed, bool TooSoon, string AuthorizationId, PaymentOperationException? Exception);

    private async Task<RenewResult> TryRenewAuthorizationAsync(
        Order order,
        Payment payment,
        string authorizationId,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var reauthorized = await _payPal.ReauthorizeAsync(
                authorizationId,
                payment.AuthorizedAmount,
                currency,
                $"eshop-order-{order.Id}-reauth-{Guid.NewGuid():N}",
                cancellationToken);

            var newId = string.IsNullOrWhiteSpace(reauthorized.Id) ? authorizationId : reauthorized.Id!;
            payment.RecordReauthorization(
                newId,
                reauthorized.Status ?? "CREATED",
                MoneyFormat.ParseDate(reauthorized.ExpirationTime),
                MoneyFormat.ParseDate(reauthorized.CreateTime) ?? DateTimeOffset.UtcNow);
            _logger.LogInformation("Renewed authorization {AuthorizationId} for order {OrderId}", newId, order.Id);
            return new RenewResult(true, false, newId, null);
        }
        catch (PayPalApiException ex) when (ex.HasIssue("REAUTHORIZATION_TOO_SOON"))
        {
            return new RenewResult(false, true, authorizationId, null);
        }
        catch (PayPalApiException ex)
        {
            var action = new PaymentOperationException(
                409,
                "AUTHORIZATION_CANNOT_BE_RENEWED",
                $"Authorization {authorizationId} for order {order.Id} is stale and PayPal could not renew it. Cancel the order and have the shopper place a new order and pay again. PayPal: {Describe(ex)}",
                CollectIssues(ex));
            return new RenewResult(false, false, authorizationId, action);
        }
    }

    private async Task<PayPalCaptureDto?> TryRecoverCaptureAsync(
        Order order,
        Payment payment,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.ProviderOrderId))
        {
            return null;
        }

        try
        {
            var payPalOrder = await _payPal.GetOrderAsync(payment.ProviderOrderId!, cancellationToken);
            var capture = payPalOrder?.PurchaseUnits?
                .SelectMany(u => u.Payments?.Captures ?? new List<PayPalCaptureDto>())
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id));
            if (capture is null)
            {
                return null;
            }

            var currency = payment.Currency;
            var capturedAmount = MoneyFormat.Round(
                capture.Amount?.Value is not null ? MoneyFormat.Parse(capture.Amount.Value) : payment.AuthorizedAmount,
                currency);
            var fee = MoneyFormat.Round(
                capture.SellerReceivableBreakdown?.PayPalFee?.Value is not null
                    ? MoneyFormat.Parse(capture.SellerReceivableBreakdown.PayPalFee.Value)
                    : 0m,
                currency);
            var net = MoneyFormat.Round(
                capture.SellerReceivableBreakdown?.NetAmount?.Value is not null
                    ? MoneyFormat.Parse(capture.SellerReceivableBreakdown.NetAmount.Value)
                    : capturedAmount - fee,
                currency);

            payment.RecordCapture(capture.Id!, capture.Status ?? "COMPLETED", capturedAmount, fee, net);
            order.MarkFulfilled();
            await _db.SaveChangesAsync(cancellationToken);
            return capture;
        }
        catch (PayPalApiException ex)
        {
            _logger.LogWarning("Could not recover capture for order {OrderId}: {Error}", order.Id, Describe(ex));
            return null;
        }
    }

    private static bool IsAuthorizationStale(PayPalAuthorizationDto current, DateTimeOffset? storedAuthorizedAt)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = MoneyFormat.ParseDate(current.ExpirationTime);
        if (expires.HasValue && now >= expires.Value)
        {
            return true;
        }

        var created = MoneyFormat.ParseDate(current.CreateTime) ?? storedAuthorizedAt;
        if (created.HasValue && now >= created.Value.AddDays(3))
        {
            return true;
        }

        return false;
    }

    private static bool IsPayerActionRequired(PayPalOrderDto order)
    {
        if (string.Equals(order.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return order.Links?.Any(l =>
            string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static PayPalAuthorizationDto? FindAuthorization(PayPalOrderDto order)
    {
        return order.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? new List<PayPalAuthorizationDto>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
    }

    private static CardPaymentInput NormalizeCard(CardPaymentInput input)
    {
        var name = input.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(400, "INVALID_CARD", "Cardholder name is required.");
        }

        var number = new string((input.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "INVALID_CARD", "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(input.Expiry);
        var securityCode = new string((input.SecurityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (securityCode.Length is < 3 or > 4)
        {
            throw new PaymentOperationException(400, "INVALID_CARD", "Card security code must contain 3 or 4 digits.");
        }

        CardBillingAddress? billing = null;
        if (input.BillingAddress is not null)
        {
            var country = input.BillingAddress.CountryCode?.Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(country) || country.Length != 2)
            {
                throw new PaymentOperationException(400, "INVALID_BILLING_ADDRESS", "Billing address countryCode must be a two-letter ISO country code.");
            }

            billing = new CardBillingAddress
            {
                AddressLine1 = input.BillingAddress.AddressLine1?.Trim(),
                AddressLine2 = input.BillingAddress.AddressLine2?.Trim(),
                City = input.BillingAddress.City?.Trim(),
                State = input.BillingAddress.State?.Trim(),
                PostalCode = input.BillingAddress.PostalCode?.Trim(),
                CountryCode = country
            };
        }

        return new CardPaymentInput
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = billing
        };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        string? year = null;
        string? month = null;

        if (value.Length == 7 && value[4] == '-' && int.TryParse(value[..4], out _) && int.TryParse(value[5..], out _))
        {
            year = value[..4];
            month = value[5..];
        }
        else if (value.Length == 7 && value[4] == '/' && int.TryParse(value[..4], out _) && int.TryParse(value[5..], out _))
        {
            year = value[..4];
            month = value[5..];
        }
        else if (value.Length == 7 && value[2] == '/' && int.TryParse(value[..2], out _) && int.TryParse(value[3..], out _))
        {
            month = value[..2];
            year = value[3..];
        }
        else if (value.Length == 7 && value[2] == '-' && int.TryParse(value[..2], out _) && int.TryParse(value[3..], out _))
        {
            month = value[..2];
            year = value[3..];
        }

        if (year is null || month is null || month.Length != 2 || int.Parse(month) is < 1 or > 12)
        {
            throw new PaymentOperationException(400, "INVALID_CARD", "Card expiry must be in YYYY-MM format.");
        }

        return $"{year}-{month}";
    }

    private static PayPalCardRequestDto ToPayPalCard(CardPaymentInput card)
    {
        PayPalAddressDto? billing = null;
        if (card.BillingAddress is not null)
        {
            billing = new PayPalAddressDto
            {
                AddressLine1 = card.BillingAddress.AddressLine1,
                AddressLine2 = card.BillingAddress.AddressLine2,
                AdminArea2 = card.BillingAddress.City,
                AdminArea1 = card.BillingAddress.State,
                PostalCode = card.BillingAddress.PostalCode,
                CountryCode = card.BillingAddress.CountryCode
            };
        }

        return new PayPalCardRequestDto
        {
            Name = card.Name,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = billing
        };
    }

    private static PaymentOperationException MapPayPalException(PayPalApiException ex, string action, int defaultClientStatus)
    {
        var issues = CollectIssues(ex);
        var detailText = ex.DescribeIssues();
        var message = string.IsNullOrWhiteSpace(detailText)
            ? $"PayPal could not {action}: {ex.Message}"
            : $"PayPal could not {action}: {ex.Message} ({detailText})";

        if (ex.StatusCode is 401 or 403)
        {
            return new PaymentOperationException(502, "PAYPAL_AUTHENTICATION_FAILED", $"PayPal rejected the merchant credentials while trying to {action}.", issues);
        }

        if (ex.StatusCode >= 500)
        {
            return new PaymentOperationException(502, "PAYPAL_UPSTREAM_ERROR", $"PayPal returned an error while trying to {action}. {message}", issues);
        }

        var code = ex.Details.FirstOrDefault()?.Issue ?? ex.Name;
        return new PaymentOperationException(defaultClientStatus, code, message, issues);
    }

    private static List<string> CollectIssues(PayPalApiException ex)
    {
        var issues = ex.Details
            .Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.Issue : $"{d.Issue}: {d.Description}")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        if (ex.DebugId is not null)
        {
            issues.Add($"PayPal debug_id: {ex.DebugId}");
        }

        return issues;
    }

    private static string Describe(PayPalApiException ex)
    {
        var detailText = ex.DescribeIssues();
        return string.IsNullOrWhiteSpace(detailText) ? ex.Message : $"{ex.Message} ({detailText})";
    }

    private static string ShortHash(string value, int length)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return hex[..Math.Min(length, hex.Length)];
    }
}
