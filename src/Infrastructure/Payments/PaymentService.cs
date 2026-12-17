using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService
{
    private const string PayPalIdPrefix = "ESHOP-";
    private static readonly Regex DigitsRegex = new("^[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex ExpiryRegex = new("^[0-9]{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    private readonly CatalogContext _context;
    private readonly PayPalClient _payPalClient;
    private readonly KeyedLock _keyedLock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        PayPalClient payPalClient,
        KeyedLock keyedLock,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _keyedLock = keyedLock;
        _logger = logger;
    }

    public async Task<OrderView> CreateOrderAsync(string buyerId, CreateOrderInput input, CancellationToken cancellationToken)
    {
        if (input.Items == null || input.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "EMPTY_ORDER", "At least one catalog item is required.");
        }

        if (input.Items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "INVALID_QUANTITY", "All item quantities must be greater than zero.");
        }

        var mergedItems = input.Items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new CreateOrderItemInput { CatalogItemId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .ToList();

        var catalogItemIds = mergedItems.Select(i => i.CatalogItemId).ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => catalogItemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missingIds = catalogItemIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentOperationException(400, "CATALOG_ITEM_NOT_FOUND", $"Unknown catalog item id(s): {string.Join(", ", missingIds)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requested in mergedItems)
        {
            var catalogItem = catalogItems.First(c => c.Id == requested.CatalogItemId);
            var itemOrdered = new CatalogItemOrdered(
                catalogItem.Id,
                catalogItem.Name,
                string.IsNullOrWhiteSpace(catalogItem.PictureUri) ? "eCatalog-item-default.png" : catalogItem.PictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requested.Quantity));
        }

        var address = BuildShippingAddress(input.ShippingAddress);
        var order = new Order(buyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        var currency = _payPalClient.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentOperationException(500, "PAYPAL_CONFIGURATION", "PayPal:Currency is not configured.");
        }

        var payment = new OrderPayment(order.Id, buyerId, currency.ToUpperInvariant(), order.Total());
        _context.OrderPayments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for buyer with total {Total} {Currency} awaiting payment.", order.Id, payment.Amount, payment.Currency);
        return MapOrder(order, payment);
    }

    public async Task<SavedPaymentMethodView> SavePaymentMethodAsync(string buyerId, PayPalCardInput card, CancellationToken cancellationToken)
    {
        var normalizedCard = NormalizeAndValidateCard(card);
        var requestId = $"eshop-vault-{Guid.NewGuid():N}";

        try
        {
            var token = await _payPalClient.CreatePaymentTokenAsync(normalizedCard, buyerId, requestId, cancellationToken);
            if (string.IsNullOrWhiteSpace(token.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_EMPTY_RESPONSE", "PayPal did not return a payment method token id.");
            }

            var lastDigits = !string.IsNullOrWhiteSpace(token.LastDigits)
                ? token.LastDigits
                : normalizedCard.Number[^4..];
            var brand = !string.IsNullOrWhiteSpace(token.Brand) ? token.Brand : "UNKNOWN";

            var saved = new SavedPaymentMethod(
                buyerId,
                token.Id,
                brand,
                lastDigits,
                token.Expiry ?? normalizedCard.Expiry,
                token.CardholderName ?? normalizedCard.Name,
                token.CardType);

            _context.SavedPaymentMethods.Add(saved);
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Saved payment method {PaymentMethodId} for buyer with brand {Brand} ending {Last4}.", saved.Id, saved.Brand, saved.LastDigits);
            return MapSavedPaymentMethod(saved);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "Save card");
        }
    }

    public async Task<List<SavedPaymentMethodView>> ListPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _context.SavedPaymentMethods
            .Where(m => m.BuyerId == buyerId)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        return methods.Select(MapSavedPaymentMethod).ToList();
    }

    public async Task<SavedPaymentMethodView> DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var method = await _context.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);

        if (method == null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(method.PayPalPaymentTokenId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
            _logger.LogInformation("PayPal vault token for payment method {PaymentMethodId} was already absent; removing local record.", paymentMethodId);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "Delete card");
        }

        var view = MapSavedPaymentMethod(method);
        _context.SavedPaymentMethods.Remove(method);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted saved payment method {PaymentMethodId} for buyer.", paymentMethodId);
        return view;
    }

    public async Task<OrderView> PayOrderAsync(
        string buyerId,
        int orderId,
        int? paymentMethodId,
        PayPalCardInput? card,
        CancellationToken cancellationToken)
    {
        using var _ = await _keyedLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var (order, payment) = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (payment == null)
        {
            var currency = _payPalClient.Currency;
            if (string.IsNullOrWhiteSpace(currency))
            {
                throw new PaymentOperationException(500, "PAYPAL_CONFIGURATION", "PayPal:Currency is not configured.");
            }
            payment = new OrderPayment(order.Id, order.BuyerId, currency.ToUpperInvariant(), order.Total());
            _context.OrderPayments.Add(payment);
            await _context.SaveChangesAsync(cancellationToken);
        }

        if (order.OrderStatus == OrderStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", "This order has been cancelled and cannot be paid.");
        }

        if (!string.IsNullOrWhiteSpace(payment.AuthorizationId)
            && payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return MapOrder(order, payment);
        }

        if (!string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            return MapOrder(order, payment);
        }

        if (paymentMethodId.HasValue && card != null)
        {
            throw new PaymentOperationException(400, "AMBIGUOUS_PAYMENT_SOURCE", "Provide either card details or paymentMethodId, not both.");
        }

        if (!paymentMethodId.HasValue && card == null)
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide card details or a saved paymentMethodId.");
        }

        PayPalCardInput? normalizedCard = null;
        string? vaultId = null;
        string? savedBrand = null;
        string? savedLast4 = null;

        if (paymentMethodId.HasValue)
        {
            var saved = await _context.SavedPaymentMethods
                .FirstOrDefaultAsync(m => m.Id == paymentMethodId.Value && m.BuyerId == buyerId, cancellationToken);
            if (saved == null)
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
            }
            vaultId = saved.PayPalPaymentTokenId;
            savedBrand = saved.Brand;
            savedLast4 = saved.LastDigits;
        }
        else
        {
            normalizedCard = NormalizeAndValidateCard(card!);
        }

        payment.BeginAttempt();
        var attempt = payment.Attempt;
        await _context.SaveChangesAsync(cancellationToken);

        try
        {
            if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
            {
                var invoiceId = $"{PayPalIdPrefix}{order.Id}-{attempt}-{Guid.NewGuid():N}";
                var customId = $"{PayPalIdPrefix}{order.Id}-{payment.PaymentKey[..12]}";
                var createRequestId = $"eshop-{payment.PaymentKey}-create-{attempt}";
                var payPalOrder = await _payPalClient.CreateOrderAsync(
                    invoiceId,
                    customId,
                    $"eShopOnWeb order {order.Id}",
                    payment.Amount,
                    payment.Currency,
                    createRequestId,
                    cancellationToken);

                if (string.IsNullOrWhiteSpace(payPalOrder.Id))
                {
                    throw new PaymentOperationException(502, "PAYPAL_EMPTY_RESPONSE", "PayPal did not return an order id.");
                }

                payment.SetPayPalOrder(payPalOrder.Id, invoiceId, customId);
                await _context.SaveChangesAsync(cancellationToken);
            }

            var authorizeRequestId = $"eshop-{payment.PaymentKey}-auth-{attempt}";
            var authorization = await _payPalClient.AuthorizeOrderAsync(
                payment.PayPalOrderId!,
                normalizedCard,
                vaultId,
                authorizeRequestId,
                cancellationToken);

            if (authorization.RequiresPayerAction)
            {
                payment.ClearPayPalOrder();
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(
                    409,
                    "PAYER_ACTION_REQUIRED",
                    "PayPal requires the shopper to approve this card payment in a browser (payer-action). Browser approval is not supported by this integration; use a card that completes without a challenge.");
            }

            if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
            {
                payment.ClearPayPalOrder();
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(
                    502,
                    "PAYPAL_NO_AUTHORIZATION",
                    $"PayPal did not return an authorization for order {orderId} (PayPal order status: {authorization.OrderStatus ?? "unknown"}).");
            }

            payment.RecordAuthorization(
                authorization.AuthorizationId,
                authorization.AuthorizationStatus ?? "CREATED",
                authorization.ExpiresAt,
                authorization.Amount ?? payment.Amount);

            payment.RecordPaymentMethod(
                paymentMethodId,
                savedBrand ?? authorization.CardBrand,
                savedLast4 ?? authorization.CardLast4);

            order.MarkAuthorized();
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Authorized order {OrderId}: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount} {Currency}.",
                order.Id,
                payment.PayPalOrderId,
                payment.AuthorizationId,
                payment.AuthorizedAmount,
                payment.Currency);

            return MapOrder(order, payment);
        }
        catch (PayPalApiException ex)
        {
            payment.ClearPayPalOrder();
            await _context.SaveChangesAsync(cancellationToken);
            throw MapPayPalException(ex, "Authorize payment");
        }
    }

    public async Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _keyedLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var (order, payment) = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || payment == null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (!string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            return MapOrder(order, payment);
        }

        if (order.OrderStatus == OrderStatus.Cancelled || payment.Status == PaymentStatus.Voided)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", "This order was cancelled and its authorization released; it cannot be fulfilled.");
        }

        if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED", "This order has not been authorized. Pay the order before fulfilling it.");
        }

        PayPalAuthorizationDetails details;
        try
        {
            details = await _payPalClient.GetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "Read authorization");
        }

        if (string.Equals(details.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            payment.RecordVoid("VOIDED");
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(409, "AUTHORIZATION_VOIDED", $"PayPal authorization {payment.AuthorizationId} was already voided, so the order cannot be fulfilled.");
        }

        if (string.Equals(details.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(details.Status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_ALREADY_CAPTURED", $"PayPal reports authorization {payment.AuthorizationId} is already {details.Status}. Reconcile the payment before retrying fulfilment.");
        }

        if (string.Equals(details.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_DENIED", $"PayPal denied authorization {payment.AuthorizationId}; the order cannot be fulfilled.");
        }

        if (string.Equals(details.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_PENDING", $"PayPal authorization {payment.AuthorizationId} is still pending; retry fulfilment once it clears.");
        }

        payment.RecordReauthorization(
            payment.AuthorizationId!,
            details.Status,
            details.ExpiresAt ?? payment.AuthorizationExpiresAt,
            details.Amount ?? payment.AuthorizedAmount ?? payment.Amount);
        await _context.SaveChangesAsync(cancellationToken);

        var expiresAt = details.ExpiresAt ?? payment.AuthorizationExpiresAt;
        var renewed = false;
        if (IsStale(expiresAt))
        {
            await RenewAuthorizationAsync(order, payment, cancellationToken);
            renewed = true;
        }

        try
        {
            await CaptureAsync(order, payment, cancellationToken);
            return MapOrder(order, payment);
        }
        catch (PayPalApiException ex)
        {
            if (!renewed && IsExpiredAuthorizationError(ex))
            {
                _logger.LogWarning("Capture for order {OrderId} indicated stale authorization {AuthorizationId}; renewing and retrying once.", order.Id, payment.AuthorizationId);
                await RenewAuthorizationAsync(order, payment, cancellationToken);
                try
                {
                    await CaptureAsync(order, payment, cancellationToken);
                    return MapOrder(order, payment);
                }
                catch (PayPalApiException retryEx)
                {
                    throw MapPayPalException(retryEx, "Capture payment");
                }
            }

            throw MapPayPalException(ex, "Capture payment");
        }
    }

    private async Task RenewAuthorizationAsync(Order order, OrderPayment payment, CancellationToken cancellationToken)
    {
        var oldAuthorizationId = payment.AuthorizationId!;
        try
        {
            var reauthorization = await _payPalClient.ReauthorizeAsync(
                oldAuthorizationId,
                payment.Amount,
                payment.Currency,
                $"eshop-{payment.PaymentKey}-reauth-{oldAuthorizationId}",
                cancellationToken);

            if (reauthorization.RequiresPayerAction)
            {
                throw new PaymentOperationException(409, "PAYER_ACTION_REQUIRED", "PayPal requires payer action to renew this authorization; browser approval is not supported.");
            }

            var newAuthorizationId = string.IsNullOrWhiteSpace(reauthorization.AuthorizationId)
                ? oldAuthorizationId
                : reauthorization.AuthorizationId!;

            payment.RecordReauthorization(
                newAuthorizationId,
                reauthorization.AuthorizationStatus ?? "CREATED",
                reauthorization.ExpiresAt,
                reauthorization.Amount ?? payment.Amount);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Renewed stale PayPal authorization for order {OrderId}: {OldAuthorizationId} -> {NewAuthorizationId}.", order.Id, oldAuthorizationId, newAuthorizationId);
        }
        catch (PayPalApiException ex)
        {
            var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" (PayPal debug_id: {ex.DebugId})";
            var issues = ex.Issues.Count > 0 ? $" Details: {string.Join("; ", ex.Issues)}" : string.Empty;
            throw new PaymentOperationException(
                422,
                "AUTHORIZATION_CANNOT_BE_RENEWED",
                $"PayPal authorization {oldAuthorizationId} has gone stale and can no longer be renewed ({ex.Name}: {ex.Message}).{issues} The shopper must create a new order and pay again; this order cannot be fulfilled.{debug}",
                ex.DebugId,
                ex);
        }
    }

    private async Task CaptureAsync(Order order, OrderPayment payment, CancellationToken cancellationToken)
    {
        var capture = await _payPalClient.CaptureAuthorizationAsync(
            payment.AuthorizationId!,
            payment.Amount,
            payment.Currency,
            $"eshop-{payment.PaymentKey}-capture-{payment.AuthorizationId}",
            cancellationToken);

        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_EMPTY_RESPONSE", "PayPal did not return a capture id.");
        }

        var capturedAmount = capture.CapturedAmount > 0 ? capture.CapturedAmount : payment.Amount;
        payment.RecordCapture(capture.Id, capture.Status, capturedAmount, capture.PayPalFee, capture.NetAmount);
        order.MarkFulfilled();
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Captured order {OrderId}: capture {CaptureId}, gross {Gross}, fee {Fee}, net {Net} {Currency}.",
            order.Id,
            payment.CaptureId,
            payment.CapturedAmount,
            payment.PayPalFee,
            payment.NetAmount,
            payment.Currency);
    }

    public async Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _keyedLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var (order, payment) = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (!string.IsNullOrWhiteSpace(payment?.CaptureId) || order.OrderStatus == OrderStatus.Fulfilled)
        {
            throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", "This order's payment has already been captured; cancel is not possible. Use the refunds endpoint instead.");
        }

        if (order.OrderStatus == OrderStatus.Cancelled || payment?.Status == PaymentStatus.Voided)
        {
            return MapOrder(order, payment);
        }

        if (payment == null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            order.MarkCancelled();
            if (payment != null)
            {
                payment.RecordVoid("VOIDED");
            }
            await _context.SaveChangesAsync(cancellationToken);
            return MapOrder(order, payment);
        }

        try
        {
            var details = await _payPalClient.GetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
            if (string.Equals(details.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                payment.RecordVoid("VOIDED");
                order.MarkCancelled();
                await _context.SaveChangesAsync(cancellationToken);
                return MapOrder(order, payment);
            }

            if (string.Equals(details.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(details.Status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", "PayPal reports this authorization has already been captured; use the refunds endpoint instead.");
            }

            var voidResult = await _payPalClient.VoidAuthorizationAsync(
                payment.AuthorizationId,
                $"eshop-{payment.PaymentKey}-void-{payment.AuthorizationId}",
                cancellationToken);

            payment.RecordVoid(voidResult.Status);
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Cancelled order {OrderId} and voided authorization {AuthorizationId}.", order.Id, payment.AuthorizationId);
            return MapOrder(order, payment);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "Cancel order");
        }
    }

    public async Task<RefundOperationResult> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? requestedAmount,
        string idempotencyKey,
        string? noteToPayer,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "An idempotency key is required for refunds.");
        }

        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 200)
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_TOO_LONG", "The idempotency key must be 200 characters or fewer.");
        }

        using var _ = await _keyedLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var (order, payment) = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (payment == null || string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            throw new PaymentOperationException(409, "ORDER_NOT_CAPTURED", "This order has not been captured; only captured payments can be refunded.");
        }

        var existing = payment.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing != null)
        {
            return MapRefundResult(orderId, payment, existing);
        }

        var captured = payment.CapturedAmount ?? 0m;
        var alreadyRefunded = payment.Refunds
            .Where(r => !IsFailedRefundStatus(r.Status))
            .Sum(r => r.Amount);
        var remaining = captured - alreadyRefunded;
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, "ALREADY_REFUNDED", "This payment has already been fully refunded.");
        }

        var refundAmount = requestedAmount ?? remaining;
        if (refundAmount <= 0m)
        {
            throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "The refund amount must be greater than zero.");
        }

        if (decimal.Round(refundAmount, 2) != refundAmount)
        {
            throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "The refund amount cannot have more than two decimal places.");
        }

        if (refundAmount > remaining)
        {
            throw new PaymentOperationException(
                422,
                "REFUND_EXCEEDS_CAPTURED_AMOUNT",
                $"Refund amount {refundAmount.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency} exceeds the remaining refundable captured amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency}.");
        }

        var paypalRequestId = BuildRefundRequestId(payment.PaymentKey, orderId, idempotencyKey);

        try
        {
            var refundResult = await _payPalClient.RefundCaptureAsync(
                payment.CaptureId,
                refundAmount,
                payment.Currency,
                paypalRequestId,
                noteToPayer,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(refundResult.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_EMPTY_RESPONSE", "PayPal did not return a refund id.");
            }

            var refund = new PaymentRefund(payment.Id, order.Id, idempotencyKey, refundResult.Amount > 0 ? refundResult.Amount : refundAmount, payment.Currency);
            refund.RecordPayPalResult(refundResult.Id, refundResult.Status, refundResult.Amount > 0 ? refundResult.Amount : null);
            _context.PaymentRefunds.Add(refund);

            var newTotal = alreadyRefunded + (IsFailedRefundStatus(refund.Status) ? 0m : refund.Amount);
            payment.RecordRefunded(newTotal);
            order.SetPaymentStatus(payment.Status);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded order {OrderId}: refund {RefundId}, amount {Amount} {Currency}, status {Status}, total refunded {RefundedTotal}.",
                order.Id,
                refund.PayPalRefundId,
                refund.Amount,
                refund.Currency,
                refund.Status,
                payment.RefundedAmount);

            return MapRefundResult(orderId, payment, refund);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "Refund payment");
        }
    }

    public async Task<List<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.OrderPayments
            .Include(p => p.Refunds)
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken);
        var paymentByOrderId = payments.ToDictionary(p => p.OrderId);

        return orders
            .Select(o => MapOrder(o, paymentByOrderId.TryGetValue(o.Id, out var payment) ? payment : null))
            .ToList();
    }

    public async Task<OrderView> GetOrderAsync(string buyerId, int orderId, CancellationToken cancellationToken)
    {
        var (order, payment) = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        return MapOrder(order, payment);
    }

    public async Task<ReconciliationResult> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'to' date must be greater than or equal to the 'from' date.");
        }

        var transactions = await FetchAllPayPalTransactionsAsync(from, to, cancellationToken);

        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .ToListAsync(cancellationToken);
        var payments = await _context.OrderPayments
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);
        var paymentByOrderId = payments.ToDictionary(p => p.OrderId);

        var lookup = new Dictionary<string, (int OrderId, string MatchType)>(StringComparer.OrdinalIgnoreCase);
        foreach (var payment in payments)
        {
            AddLookup(lookup, payment.PayPalOrderId, payment.OrderId, "PayPalOrderId");
            AddLookup(lookup, payment.AuthorizationId, payment.OrderId, "AuthorizationId");
            AddLookup(lookup, payment.CaptureId, payment.OrderId, "CaptureId");
            AddLookup(lookup, payment.InvoiceId, payment.OrderId, "InvoiceId");
            AddLookup(lookup, payment.CustomId, payment.OrderId, "CustomId");
            foreach (var refund in payment.Refunds)
            {
                AddLookup(lookup, refund.PayPalRefundId, payment.OrderId, "RefundId");
            }
        }

        var result = new ReconciliationResult
        {
            From = from,
            To = to,
            PayPalTransactionCount = transactions.Count
        };

        var matchedOrderIds = new HashSet<int>();

        foreach (var transaction in transactions)
        {
            var view = MapTransaction(transaction);
            result.PayPalTransactions.Add(view);

            var match = FindMatch(transaction, lookup);
            if (match.HasValue)
            {
                matchedOrderIds.Add(match.Value.OrderId);
                result.Matched.Add(new ReconciliationMatchView
                {
                    Transaction = view,
                    OrderId = match.Value.OrderId,
                    MatchType = match.Value.MatchType
                });
            }
            else
            {
                result.UnmatchedPayPalTransactions.Add(view);
            }
        }

        foreach (var order in orders)
        {
            paymentByOrderId.TryGetValue(order.Id, out var payment);
            if (payment == null)
            {
                continue;
            }

            if (matchedOrderIds.Contains(order.Id))
            {
                continue;
            }

            var hasPayPalIdentifier = !string.IsNullOrWhiteSpace(payment.PayPalOrderId)
                || !string.IsNullOrWhiteSpace(payment.AuthorizationId)
                || !string.IsNullOrWhiteSpace(payment.CaptureId)
                || payment.Refunds.Any(r => !string.IsNullOrWhiteSpace(r.PayPalRefundId));
            if (!hasPayPalIdentifier)
            {
                continue;
            }

            var inRange = IsInRange(order.OrderDate, from, to)
                || IsInRange(payment.CreatedAt, from, to)
                || IsInRange(payment.UpdatedAt, from, to);
            if (!inRange)
            {
                continue;
            }

            result.UnmatchedEshopOrders.Add(new UnmatchedEshopOrderView
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                OrderStatus = order.OrderStatus.ToString(),
                PaymentStatus = order.PaymentStatus.ToString(),
                Amount = payment.Amount,
                Currency = payment.Currency,
                CapturedAmount = payment.CapturedAmount,
                RefundedAmount = payment.RefundedAmount,
                PayPalOrderId = payment.PayPalOrderId,
                AuthorizationId = payment.AuthorizationId,
                CaptureId = payment.CaptureId
            });
        }

        result.MatchedCount = result.Matched.Count;
        result.UnmatchedPayPalTransactionCount = result.UnmatchedPayPalTransactions.Count;
        result.UnmatchedEshopOrderCount = result.UnmatchedEshopOrders.Count;
        return result;
    }

    private async Task<List<PayPalTransaction>> FetchAllPayPalTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var all = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var windowStart = from;

        while (windowStart <= to)
        {
            var windowEnd = windowStart.AddDays(30);
            if (windowEnd > to)
            {
                windowEnd = to;
            }

            var page = 1;
            while (true)
            {
                var response = await _payPalClient.SearchTransactionsAsync(windowStart, windowEnd, page, pageSize, cancellationToken);
                foreach (var transaction in response.Transactions)
                {
                    var key = string.Join("|",
                        transaction.TransactionId,
                        transaction.TransactionEventCode,
                        transaction.InitiationDate?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                        transaction.Amount?.ToString("0.00", CultureInfo.InvariantCulture),
                        transaction.Status,
                        transaction.PayPalReferenceId);
                    if (seen.Add(key))
                    {
                        all.Add(transaction);
                    }
                }

                if (response.Transactions.Count == 0)
                {
                    break;
                }

                if (response.TotalPages > 0)
                {
                    if (page >= response.TotalPages)
                    {
                        break;
                    }
                }
                else if (response.Transactions.Count < pageSize)
                {
                    break;
                }

                page++;
                if (page > 1000)
                {
                    break;
                }
            }

            if (windowEnd >= to)
            {
                break;
            }

            windowStart = windowEnd;
        }

        return all;
    }

    private static void AddLookup(Dictionary<string, (int OrderId, string MatchType)> lookup, string? key, int orderId, string matchType)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lookup.TryAdd(key, (orderId, matchType));
    }

    private static (int OrderId, string MatchType)? FindMatch(PayPalTransaction transaction, Dictionary<string, (int OrderId, string MatchType)> lookup)
    {
        var candidates = new[]
        {
            transaction.TransactionId,
            transaction.PayPalReferenceId,
            transaction.InvoiceId,
            transaction.CustomField
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && lookup.TryGetValue(candidate, out var match))
            {
                return match;
            }
        }

        return null;
    }

    private static bool IsInRange(DateTimeOffset value, DateTimeOffset from, DateTimeOffset to)
    {
        return value >= from && value <= to;
    }

    private static ReconciliationTransactionView MapTransaction(PayPalTransaction transaction)
    {
        return new ReconciliationTransactionView
        {
            TransactionId = transaction.TransactionId,
            PayPalReferenceId = transaction.PayPalReferenceId,
            PayPalReferenceIdType = transaction.PayPalReferenceIdType,
            TransactionEventCode = transaction.TransactionEventCode,
            InitiationDate = transaction.InitiationDate,
            Status = transaction.Status,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            FeeAmount = transaction.FeeAmount,
            InvoiceId = transaction.InvoiceId,
            CustomField = transaction.CustomField,
            InstrumentType = transaction.InstrumentType,
            InstrumentSubType = transaction.InstrumentSubType
        };
    }

    private async Task<(Order? Order, OrderPayment? Payment)> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await _context.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

        if (order == null)
        {
            return (null, null);
        }

        var payment = await _context.OrderPayments
            .Include(p => p.Refunds)
            .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

        return (order, payment);
    }

    private static Address BuildShippingAddress(CreateOrderShippingAddress? input)
    {
        if (input == null)
        {
            return new Address("Not provided", "Not provided", string.Empty, "US", "00000");
        }

        return new Address(
            string.IsNullOrWhiteSpace(input.Street) ? "Not provided" : input.Street!,
            string.IsNullOrWhiteSpace(input.City) ? "Not provided" : input.City!,
            input.State ?? string.Empty,
            string.IsNullOrWhiteSpace(input.Country) ? "US" : input.Country!,
            string.IsNullOrWhiteSpace(input.ZipCode) ? "00000" : input.ZipCode!);
    }

    private static PayPalCardInput NormalizeAndValidateCard(PayPalCardInput card)
    {
        if (card == null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }

        var number = (card.Number ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty).Trim();
        if (!DigitsRegex.IsMatch(number) || number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_NUMBER", "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (!ExpiryRegex.IsMatch(expiry))
        {
            throw new PaymentOperationException(400, "INVALID_CARD_EXPIRY", "Card expiry must be in YYYY-MM format or a valid MM/YY or MM/YYYY value.");
        }

        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (!DigitsRegex.IsMatch(securityCode) || securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_SECURITY_CODE", "Card security code must be 3 or 4 digits.");
        }

        var name = string.IsNullOrWhiteSpace(card.Name) ? "Card Holder" : card.Name.Trim();
        var address = card.BillingAddress ?? new PayPalAddressInput { CountryCode = "US" };
        if (string.IsNullOrWhiteSpace(address.CountryCode))
        {
            address.CountryCode = "US";
        }
        if (string.IsNullOrWhiteSpace(address.AddressLine1))
        {
            address.AddressLine1 = "Not provided";
        }
        if (string.IsNullOrWhiteSpace(address.AdminArea2))
        {
            address.AdminArea2 = "Not provided";
        }
        if (string.IsNullOrWhiteSpace(address.PostalCode))
        {
            address.PostalCode = "00000";
        }

        return new PayPalCardInput
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = address
        };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            return string.Empty;
        }

        var value = expiry.Trim();
        if (ExpiryRegex.IsMatch(value))
        {
            return value;
        }

        var match = Regex.Match(value, "^(0?[1-9]|1[0-2])/([0-9]{2}|[0-9]{4})$");
        if (match.Success)
        {
            var month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var yearText = match.Groups[2].Value;
            var year = yearText.Length == 2 ? 2000 + int.Parse(yearText, CultureInfo.InvariantCulture) : int.Parse(yearText, CultureInfo.InvariantCulture);
            return $"{year:0000}-{month:00}";
        }

        return value;
    }

    private static bool IsStale(DateTimeOffset? expiresAt)
    {
        return expiresAt.HasValue && expiresAt.Value <= DateTimeOffset.UtcNow.AddMinutes(1);
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        var text = string.Join(" ", new[] { ex.Name, ex.Message }.Concat(ex.Issues));
        return text.Contains("EXPIR", StringComparison.OrdinalIgnoreCase)
            || text.Contains("HONOR", StringComparison.OrdinalIgnoreCase)
            || text.Contains("STALE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFailedRefundStatus(string? status)
    {
        return string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildRefundRequestId(string paymentKey, int orderId, string idempotencyKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{paymentKey}:{orderId}:{idempotencyKey}")))[..32].ToLowerInvariant();
        return $"eshop-refund-{hash}";
    }

    private PaymentOperationException MapPayPalException(PayPalApiException ex, string operation)
    {
        var status = ex.StatusCode switch
        {
            400 or 422 => 422,
            409 => 409,
            _ => 502
        };

        var issues = ex.Issues.Count > 0 ? $" Details: {string.Join("; ", ex.Issues)}" : string.Empty;
        var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" (PayPal debug_id: {ex.DebugId})";
        return new PaymentOperationException(
            status,
            $"PAYPAL_{ex.Name}",
            $"{operation} failed: {ex.Message}{issues}{debug}",
            ex.DebugId,
            ex);
    }

    private static SavedPaymentMethodView MapSavedPaymentMethod(SavedPaymentMethod method)
    {
        return new SavedPaymentMethodView
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.LastDigits,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CardType = method.CardType,
            CreatedAt = method.CreatedAt
        };
    }

    private static RefundOperationResult MapRefundResult(int orderId, OrderPayment payment, PaymentRefund refund)
    {
        var captured = payment.CapturedAmount ?? 0m;
        var remaining = Math.Max(0m, captured - payment.RefundedAmount);
        return new RefundOperationResult
        {
            RefundId = refund.PayPalRefundId ?? refund.Id.ToString(CultureInfo.InvariantCulture),
            OrderId = orderId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status ?? string.Empty,
            IdempotencyKey = refund.IdempotencyKey,
            RefundedTotal = payment.RefundedAmount,
            RemainingRefundableAmount = remaining,
            CreatedAt = refund.CreatedAt
        };
    }

    private static OrderView MapOrder(Order order, OrderPayment? payment)
    {
        return new OrderView
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            OrderStatus = order.OrderStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = payment?.Currency ?? string.Empty,
            ShipToAddress = new ShippingAddressView
            {
                Street = order.ShipToAddress.Street,
                City = order.ShipToAddress.City,
                State = order.ShipToAddress.State,
                Country = order.ShipToAddress.Country,
                ZipCode = order.ShipToAddress.ZipCode
            },
            Items = order.OrderItems.Select(i => new OrderItemView
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                PictureUri = i.ItemOrdered.PictureUri,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList(),
            Payment = payment == null ? null : MapPayment(payment)
        };
    }

    private static PaymentView MapPayment(OrderPayment payment)
    {
        var remaining = payment.CapturedAmount.HasValue
            ? Math.Max(0m, payment.CapturedAmount.Value - payment.RefundedAmount)
            : (decimal?)null;

        return new PaymentView
        {
            Status = payment.Status.ToString(),
            Currency = payment.Currency,
            Amount = payment.Amount,
            PayPalOrderId = payment.PayPalOrderId,
            InvoiceId = payment.InvoiceId,
            CustomId = payment.CustomId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAmount = payment.AuthorizedAmount,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            RefundedAmount = payment.RefundedAmount,
            RemainingRefundableAmount = remaining,
            PaymentMethodId = payment.PaymentMethodId,
            PaymentMethodBrand = payment.PaymentMethodBrand,
            PaymentMethodLast4 = payment.PaymentMethodLast4,
            Refunds = payment.Refunds
                .OrderBy(r => r.CreatedAt)
                .Select(r => new RefundView
                {
                    RefundId = r.PayPalRefundId ?? r.Id.ToString(CultureInfo.InvariantCulture),
                    Amount = r.Amount,
                    Currency = r.Currency,
                    Status = r.Status ?? string.Empty,
                    IdempotencyKey = r.IdempotencyKey,
                    CreatedAt = r.CreatedAt
                })
                .ToList()
        };
    }
}
