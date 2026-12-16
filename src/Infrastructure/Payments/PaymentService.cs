using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _timeProvider;
    private readonly string _currency;

    public PaymentService(
        CatalogContext db,
        IPayPalClient payPal,
        IOptions<PayPalOptions> options,
        ILogger<PaymentService> logger,
        IUriComposer uriComposer,
        TimeProvider timeProvider)
    {
        _db = db;
        _payPal = payPal;
        _options = options.Value;
        _logger = logger;
        _uriComposer = uriComposer;
        _timeProvider = timeProvider;

        if (string.IsNullOrWhiteSpace(_options.Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        }

        _currency = _options.Currency.Trim().ToUpperInvariant();
    }

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderLineInput> lines,
        ShippingAddressInput? shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        if (lines is null || lines.Count == 0)
        {
            throw new PaymentOperationException(400, "ITEMS_REQUIRED", "At least one catalog item is required.");
        }

        var grouped = new Dictionary<int, int>();
        foreach (var line in lines)
        {
            if (line.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_CATALOG_ITEM", "Each item must have a positive catalogItemId.");
            }

            if (line.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_QUANTITY", "Each item must have a positive quantity.");
            }

            grouped[line.CatalogItemId] = grouped.TryGetValue(line.CatalogItemId, out var existing)
                ? existing + line.Quantity
                : line.Quantity;
        }

        var ids = grouped.Keys.ToArray();
        var catalogItems = await _db.CatalogItems
            .Where(i => ids.Contains(i.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.Where(id => catalogItems.All(i => i.Id != id)).ToArray();
        if (missing.Length > 0)
        {
            throw new PaymentOperationException(
                400,
                "CATALOG_ITEM_NOT_FOUND",
                $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var address = BuildAddress(shippingAddress);
        var orderItems = new List<OrderItem>();
        foreach (var entry in grouped)
        {
            var catalogItem = catalogItems.First(i => i.Id == entry.Key);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, entry.Value));
        }

        var order = new Order(buyerId, address, orderItems);
        order.SetCurrency(_currency);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for shopper {BuyerId} with total {Total} {Currency}.",
            order.Id, buyerId, order.Total(), _currency);
        return order;
    }

    public async Task<OrderWithRefunds> PayOrderAsync(
        string buyerId,
        int orderId,
        PaymentCardInput? card,
        int? savedPaymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            if (order.Status is OrderStatus.Authorized or OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
            }

            if (order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "This order has been cancelled and cannot be paid.");
            }

            if (order.Status != OrderStatus.AwaitingPayment)
            {
                throw new PaymentOperationException(409, "INVALID_ORDER_STATE", $"Order is in state {order.Status} and cannot be paid.");
            }

            PayPalCardPaymentSource cardSource;
            string? cardBrand = null;
            string? cardLast4 = null;
            int? usedSavedPaymentMethodId = null;
            var hasCardInput = HasCardInput(card);

            if (savedPaymentMethodId.HasValue && hasCardInput)
            {
                throw new PaymentOperationException(400, "AMBIGUOUS_PAYMENT_SOURCE", "Provide either card details or paymentMethodId, not both.");
            }

            if (savedPaymentMethodId.HasValue)
            {
                var saved = await _db.PaymentMethods.FirstOrDefaultAsync(
                    p => p.Id == savedPaymentMethodId.Value && p.OwnerId == buyerId,
                    cancellationToken);

                if (saved is null)
                {
                    throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
                }

                if (string.IsNullOrWhiteSpace(saved.PayPalPaymentTokenId))
                {
                    throw new PaymentOperationException(409, "PAYMENT_METHOD_INVALID", "The saved payment method is not usable.");
                }

                cardSource = new PayPalCardPaymentSource
                {
                    VaultId = saved.PayPalPaymentTokenId,
                    UseStoredCredential = true
                };
                cardBrand = saved.Brand;
                cardLast4 = saved.Last4;
                usedSavedPaymentMethodId = saved.Id;
            }
            else
            {
                if (!hasCardInput)
                {
                    throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide card details or a saved paymentMethodId.");
                }

                var normalized = NormalizeCard(card!);
                cardSource = new PayPalCardPaymentSource
                {
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    Name = normalized.Name,
                    BillingAddress = normalized.BillingAddress
                };
            }

            var total = PaymentAmounts.Normalize(order.Total(), _currency);
            if (total <= 0m)
            {
                throw new PaymentOperationException(400, "INVALID_ORDER_TOTAL", "Order total must be greater than zero.");
            }

            var request = new PayPalCreateOrderRequest
            {
                CurrencyCode = _currency,
                Amount = total,
                ReferenceId = $"order-{order.Id}",
                CustomId = BuildCustomId(order),
                InvoiceId = BuildInvoiceId(order),
                Description = $"eShop order {order.Id}",
                Card = cardSource
            };

            PayPalOrderResult result;
            try
            {
                result = await _payPal.CreateOrderAsync(
                    request,
                    $"pay-{order.PaymentAttemptKey}",
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                if (ex.StatusCode >= 400 && ex.StatusCode < 500)
                {
                    order.RotatePaymentAttemptKey();
                    await _db.SaveChangesAsync(cancellationToken);
                }

                throw MapPayPalException(ex, "authorize the payment");
            }

            if (result.RequiresPayerAction ||
                result.Authorization is null ||
                string.IsNullOrWhiteSpace(result.Authorization.Id))
            {
                order.RotatePaymentAttemptKey();
                await _db.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(
                    422,
                    "PAYMENT_APPROVAL_REQUIRED",
                    "PayPal requires additional shopper approval (such as a browser challenge) before this card can be authorized. No funds were held.");
            }

            var authorization = result.Authorization;
            var authorizationStatus = authorization.Status ?? "CREATED";
            if (IsAuthorizationFailureStatus(authorizationStatus))
            {
                order.RotatePaymentAttemptKey();
                await _db.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(
                    422,
                    "AUTHORIZATION_FAILED",
                    $"PayPal returned authorization status {authorizationStatus}. No funds were held.");
            }

            var authorizedAmount = PaymentAmounts.Normalize(authorization.Amount ?? total, _currency);
            order.MarkAuthorized(
                result.Id,
                authorization.Id,
                authorizationStatus,
                authorizedAmount,
                _currency,
                authorization.ExpirationTime,
                cardBrand ?? result.CardBrand,
                cardLast4 ?? result.CardLast4,
                usedSavedPaymentMethodId);

            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Authorized order {OrderId} with PayPal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount} {Currency}.",
                order.Id,
                result.Id,
                authorization.Id,
                authorizedAmount,
                _currency);

            return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<OrderWithRefunds> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
            }

            if (order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "Order is cancelled and cannot be fulfilled.");
            }

            if (order.Status == OrderStatus.AwaitingPayment || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                throw new PaymentOperationException(
                    409,
                    "PAYMENT_NOT_AUTHORIZED",
                    "Order has not been paid. The shopper must authorize payment before fulfilment.");
            }

            if (order.Status != OrderStatus.Authorized)
            {
                throw new PaymentOperationException(409, "INVALID_ORDER_STATE", $"Order is in state {order.Status} and cannot be fulfilled.");
            }

            var currency = order.PaymentCurrency ?? _currency;
            var amount = PaymentAmounts.Normalize(order.AuthorizedAmount ?? order.Total(), currency);
            if (amount <= 0m)
            {
                amount = PaymentAmounts.Normalize(order.Total(), currency);
            }

            var authorizationId = order.PayPalAuthorizationId!;
            var reauthorized = false;

            try
            {
                var authorization = await _payPal.GetAuthorizationAsync(authorizationId, cancellationToken);
                var authorizationStatus = authorization.Status ?? order.AuthorizationStatus;
                order.UpdateAuthorizationStatus(authorizationStatus ?? string.Empty);

                if (IsAuthorizationNonCapturableStatus(authorizationStatus))
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new PaymentOperationException(
                        409,
                        "AUTHORIZATION_NOT_CAPTURABLE",
                        $"Order {order.Id} authorization {authorizationId} is {authorizationStatus} and cannot be captured. If the order was already captured, reconcile it; otherwise cancel it and ask the shopper to pay again.");
                }

                if (string.Equals(authorizationStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new PaymentOperationException(
                        409,
                        "AUTHORIZATION_PENDING",
                        $"Order {order.Id} authorization {authorizationId} is still PENDING at PayPal. Try fulfilment again once the authorization is CREATED.");
                }

                var now = _timeProvider.GetUtcNow();
                if (IsAuthorizationStale(authorization, now))
                {
                    var renewed = await ReauthorizeOrThrowAsync(order, authorizationId, amount, currency, cancellationToken);
                    authorizationId = string.IsNullOrWhiteSpace(renewed.Id) ? authorizationId : renewed.Id;
                    order.MarkReauthorized(
                        authorizationId,
                        renewed.Status ?? "CREATED",
                        PaymentAmounts.Normalize(renewed.Amount ?? amount, currency),
                        renewed.ExpirationTime);
                    reauthorized = true;
                    await _db.SaveChangesAsync(cancellationToken);
                    _logger.LogInformation(
                        "Renewed stale authorization for order {OrderId}; new authorization {AuthorizationId}.",
                        order.Id,
                        authorizationId);
                }

                var capture = await CaptureAuthorizationAsync(
                    order,
                    authorizationId,
                    amount,
                    currency,
                    reauthorized,
                    cancellationToken);

                if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
                {
                    order.UpdateCaptureStatus(capture.Id, capture.Status);
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new PaymentOperationException(
                        409,
                        "CAPTURE_NOT_COMPLETED",
                        $"PayPal capture {capture.Id} for order {order.Id} returned status {capture.Status ?? "UNKNOWN"} rather than COMPLETED.");
                }

                var capturedAmount = PaymentAmounts.Normalize(capture.Amount ?? amount, currency);
                var fee = PaymentAmounts.Normalize(capture.FeeAmount ?? 0m, currency);
                var net = PaymentAmounts.Normalize(capture.NetAmount ?? (capturedAmount - fee), currency);

                order.MarkFulfilled(
                    capture.Id,
                    capture.Status ?? "COMPLETED",
                    capturedAmount,
                    fee,
                    net,
                    currency,
                    capture.CreateTime ?? _timeProvider.GetUtcNow());

                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation(
                    "Captured order {OrderId} with capture {CaptureId}, amount {Amount}, fee {Fee}, net {Net} {Currency}.",
                    order.Id,
                    capture.Id,
                    capturedAmount,
                    fee,
                    net,
                    currency);

                return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "capture the payment");
            }
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<OrderWithRefunds> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            if (order.Status == OrderStatus.Cancelled)
            {
                return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
            }

            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                throw new PaymentOperationException(
                    409,
                    "ORDER_ALREADY_FULFILLED",
                    "Order has already been fulfilled and captured; it cannot be cancelled. Use a refund instead.");
            }

            if (order.Status == OrderStatus.AwaitingPayment)
            {
                order.MarkCancelled(null);
                await _db.SaveChangesAsync(cancellationToken);
                return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
            }

            if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                order.MarkCancelled(null);
                await _db.SaveChangesAsync(cancellationToken);
                return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
            }

            var authorizationId = order.PayPalAuthorizationId!;
            try
            {
                var authorization = await _payPal.GetAuthorizationAsync(authorizationId, cancellationToken);
                if (string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    order.MarkCancelled("VOIDED");
                    await _db.SaveChangesAsync(cancellationToken);
                    return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
                }

                if (string.Equals(authorization.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(authorization.Status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                {
                    order.UpdateAuthorizationStatus(authorization.Status!);
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new PaymentOperationException(
                        409,
                        "ORDER_ALREADY_CAPTURED",
                        "The PayPal authorization has already been captured and cannot be voided. Use a refund instead.");
                }

                if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(authorization.Status, "EXPIRED", StringComparison.OrdinalIgnoreCase))
                {
                    order.MarkCancelled(authorization.Status);
                    await _db.SaveChangesAsync(cancellationToken);
                    return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
                }

                var voided = await _payPal.VoidAuthorizationAsync(
                    authorizationId,
                    $"void-{order.PaymentKey}",
                    cancellationToken);
                order.MarkCancelled(voided.Status ?? "VOIDED");
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Voided authorization {AuthorizationId} for order {OrderId}.", authorizationId, order.Id);
                return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (PayPalApiException ex)
            {
                var reason = BuildReason(ex);
                if (reason.Contains("VOID", StringComparison.OrdinalIgnoreCase) &&
                    reason.Contains("ALREADY", StringComparison.OrdinalIgnoreCase))
                {
                    order.MarkCancelled("VOIDED");
                    await _db.SaveChangesAsync(cancellationToken);
                    return new OrderWithRefunds(order, await LoadRefundsAsync(order.Id, cancellationToken));
                }

                throw MapPayPalException(ex, "void the authorization");
            }
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<RefundOperationResult> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? noteToPayer,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "An idempotencyKey is required for refunds.");
        }

        var key = idempotencyKey.Trim();
        if (key.Length > 200)
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_TOO_LONG", "idempotencyKey must be 200 characters or fewer.");
        }

        var orderLock = GetLock($"order-{orderId}");
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            var refunds = await LoadRefundsAsync(order.Id, cancellationToken);
            var existing = refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, key, StringComparison.Ordinal));
            if (existing is not null)
            {
                return new RefundOperationResult(order, refunds, existing);
            }

            if (order.Status == OrderStatus.Refunded)
            {
                throw new PaymentOperationException(409, "ORDER_FULLY_REFUNDED", "Order has already been fully refunded.");
            }

            if (order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded))
            {
                throw new PaymentOperationException(
                    409,
                    "ORDER_NOT_FULFILLED",
                    "Refunds are only possible after the order has been fulfilled and the payment captured.");
            }

            if (string.IsNullOrWhiteSpace(order.PayPalCaptureId))
            {
                throw new PaymentOperationException(409, "NO_CAPTURE", "Order has no captured PayPal payment to refund.");
            }

            var currency = order.PaymentCurrency ?? _currency;
            var capturedAmount = order.CapturedAmount ?? 0m;
            var alreadyRefunded = refunds
                .Where(r => !IsFailedRefundStatus(r.Status))
                .Sum(r => r.Amount);
            var remaining = PaymentAmounts.Normalize(capturedAmount - alreadyRefunded, currency);

            if (remaining <= 0m)
            {
                throw new PaymentOperationException(409, "NOTHING_TO_REFUND", "Order has no remaining refundable amount.");
            }

            var refundAmount = amount.HasValue
                ? PaymentAmounts.Normalize(amount.Value, currency)
                : remaining;

            if (refundAmount <= 0m)
            {
                throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
            }

            if (refundAmount > remaining)
            {
                throw new PaymentOperationException(
                    422,
                    "REFUND_EXCEEDS_CAPTURED",
                    $"Refund amount {PaymentAmounts.Format(refundAmount, currency)} {currency} exceeds the remaining refundable amount {PaymentAmounts.Format(remaining, currency)} {currency} of the captured payment.");
            }

            var requestId = BuildRefundRequestId(order.PaymentKey, key);
            PayPalRefundResult result;
            try
            {
                result = await _payPal.RefundCaptureAsync(
                    order.PayPalCaptureId!,
                    refundAmount,
                    currency,
                    string.IsNullOrWhiteSpace(noteToPayer) ? null : noteToPayer.Trim(),
                    requestId,
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "refund the payment");
            }

            var refundStatus = result.Status ?? "COMPLETED";
            if (IsFailedRefundStatus(refundStatus))
            {
                throw new PaymentOperationException(
                    422,
                    "REFUND_FAILED",
                    $"PayPal returned refund status {refundStatus} for order {order.Id}.");
            }

            if (string.IsNullOrWhiteSpace(result.Id))
            {
                throw new PaymentOperationException(502, "REFUND_ID_MISSING", "PayPal did not return a refund id.");
            }

            var appliedAmount = PaymentAmounts.Normalize(result.Amount ?? refundAmount, currency);
            var refund = new PaymentRefund(
                order.Id,
                result.Id,
                key,
                appliedAmount,
                currency,
                refundStatus,
                string.IsNullOrWhiteSpace(noteToPayer) ? null : noteToPayer.Trim());

            _db.PaymentRefunds.Add(refund);
            order.ApplyRefund(appliedAmount);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded order {OrderId} with PayPal refund {RefundId}, amount {Amount} {Currency}, status {Status}.",
                order.Id,
                result.Id,
                appliedAmount,
                currency,
                refundStatus);

            var updatedRefunds = await LoadRefundsAsync(order.Id, cancellationToken);
            return new RefundOperationResult(order, updatedRefunds, refund);
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<IReadOnlyList<OrderWithRefunds>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        if (orders.Count == 0)
        {
            return Array.Empty<OrderWithRefunds>();
        }

        var orderIds = orders.Select(o => o.Id).ToArray();
        var refunds = await _db.PaymentRefunds
            .AsNoTracking()
            .Where(r => orderIds.Contains(r.OrderId))
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var refundLookup = refunds.GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PaymentRefund>)g.ToList());

        return orders
            .Select(o => new OrderWithRefunds(
                o,
                refundLookup.TryGetValue(o.Id, out var orderRefunds) ? orderRefunds : Array.Empty<PaymentRefund>()))
            .ToList();
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to < from)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'to' date must be on or after the 'from' date.");
        }

        var transactions = await _payPal.SearchTransactionsAsync(from, to, cancellationToken);

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);

        var refunds = await _db.PaymentRefunds
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var refundLookup = refunds.GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var candidateOrders = orders
            .Where(o => o.Status is OrderStatus.Authorized or OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            .Where(o => IsOrderInRange(o, refundLookup.TryGetValue(o.Id, out var r) ? r : new List<PaymentRefund>(), from, to))
            .ToList();

        var orderMatches = new Dictionary<int, List<PayPalTransactionRecord>>();
        var matched = new List<ReconciliationMatch>();
        var payPalOnly = new List<PayPalTransactionRecord>();

        foreach (var transaction in transactions)
        {
            var order = FindMatchingOrder(transaction, candidateOrders, refundLookup);
            if (order is null)
            {
                payPalOnly.Add(transaction);
                continue;
            }

            if (!orderMatches.TryGetValue(order.Id, out var list))
            {
                list = new List<PayPalTransactionRecord>();
                orderMatches[order.Id] = list;
            }

            list.Add(transaction);
            matched.Add(new ReconciliationMatch
            {
                OrderId = order.Id,
                OrderStatus = order.Status.ToString(),
                OrderTotal = order.Total(),
                OrderCurrency = order.PaymentCurrency ?? _currency,
                PayPalOrderId = order.PayPalOrderId,
                PayPalAuthorizationId = order.PayPalAuthorizationId,
                PayPalCaptureId = order.PayPalCaptureId,
                Transaction = transaction
            });
        }

        var eshopOnly = candidateOrders
            .Where(o => !orderMatches.ContainsKey(o.Id))
            .Select(o => new ReconciliationOrderRecord
            {
                OrderId = o.Id,
                Status = o.Status.ToString(),
                Total = o.Total(),
                Currency = o.PaymentCurrency ?? _currency,
                OrderDate = o.OrderDate,
                PayPalOrderId = o.PayPalOrderId,
                PayPalAuthorizationId = o.PayPalAuthorizationId,
                PayPalCaptureId = o.PayPalCaptureId,
                PayPalRefundIds = refundLookup.TryGetValue(o.Id, out var r)
                    ? r.Select(x => x.PayPalRefundId).ToList()
                    : new List<string>()
            })
            .ToList();

        return new ReconciliationReport
        {
            From = from,
            To = to,
            PayPalTransactionCount = transactions.Count,
            EshopOrderCount = candidateOrders.Count,
            PayPalTransactions = transactions.ToList(),
            Matched = matched,
            PayPalOnly = payPalOnly,
            EshopOnly = eshopOnly
        };
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string ownerId,
        PaymentCardInput card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var normalized = NormalizeCard(card);
        var customerId = CreatePayPalCustomerId(ownerId);

        PayPalSetupTokenResult setup;
        try
        {
            setup = await _payPal.CreateSetupTokenAsync(
                new PayPalSetupTokenRequest
                {
                    CustomerId = customerId,
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = normalized.BillingAddress
                },
                $"vault-setup-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "save the card");
        }

        if (!string.IsNullOrWhiteSpace(setup.Status) &&
            !string.Equals(setup.Status, "APPROVED", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(setup.Status, "VAULTED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                422,
                "VAULT_APPROVAL_REQUIRED",
                $"PayPal returned setup token status {setup.Status}. The card could not be saved without additional shopper approval.");
        }

        if (string.IsNullOrWhiteSpace(setup.Id))
        {
            throw new PaymentOperationException(502, "VAULT_SETUP_ID_MISSING", "PayPal did not return a setup token id.");
        }

        PayPalPaymentTokenResult token;
        try
        {
            token = await _payPal.CreatePaymentTokenAsync(
                setup.Id,
                customerId,
                $"vault-token-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "vault the card");
        }

        if (string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentOperationException(502, "VAULT_TOKEN_ID_MISSING", "PayPal did not return a payment token id.");
        }

        var brand = token.CardBrand ?? setup.CardBrand ?? "CARD";
        var last4 = token.CardLast4 ?? setup.CardLast4 ?? normalized.Number[^4..];
        var expiry = token.CardExpiry ?? setup.CardExpiry ?? normalized.Expiry;
        var alias = $"{brand} ending in {last4}";

        var paymentMethod = new PaymentMethod(ownerId, token.Id, brand, last4, expiry, alias);
        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Saved payment method {PaymentMethodId} ({Brand} ending {Last4}) for shopper {OwnerId}.",
            paymentMethod.Id,
            brand,
            last4,
            ownerId);

        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        return await _db.PaymentMethods
            .AsNoTracking()
            .Where(p => p.OwnerId == ownerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(
        string ownerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var paymentMethodLock = GetLock($"payment-method-{paymentMethodId}");
        await paymentMethodLock.WaitAsync(cancellationToken);
        try
        {
            var paymentMethod = await _db.PaymentMethods.FirstOrDefaultAsync(
                p => p.Id == paymentMethodId && p.OwnerId == ownerId,
                cancellationToken);

            if (paymentMethod is null)
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
            }

            if (!string.IsNullOrWhiteSpace(paymentMethod.PayPalPaymentTokenId))
            {
                try
                {
                    await _payPal.DeletePaymentTokenAsync(paymentMethod.PayPalPaymentTokenId, cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.StatusCode == 404)
                {
                    _logger.LogInformation(
                        "PayPal vault token for payment method {PaymentMethodId} was already absent; removing local record.",
                        paymentMethod.Id);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, "delete the saved card");
                }
            }

            _db.PaymentMethods.Remove(paymentMethod);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Deleted payment method {PaymentMethodId} for shopper {OwnerId}.", paymentMethodId, ownerId);
        }
        finally
        {
            paymentMethodLock.Release();
        }
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<IReadOnlyList<PaymentRefund>> LoadRefundsAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.PaymentRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<PayPalAuthorizationResult> ReauthorizeOrThrowAsync(
        Order order,
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var renewed = await _payPal.ReauthorizeAsync(
                authorizationId,
                amount,
                currency,
                $"reauth-{order.PaymentKey}-{authorizationId}",
                cancellationToken);

            if (string.IsNullOrWhiteSpace(renewed.Id))
            {
                renewed.Id = authorizationId;
            }

            if (string.Equals(renewed.Status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(renewed.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    409,
                    "AUTHORIZATION_NOT_RENEWABLE",
                    $"Order {order.Id} has a stale authorization {authorizationId} and PayPal returned {renewed.Status} when renewing it. The order cannot be fulfilled; cancel it and ask the shopper to authorize a new payment.");
            }

            return renewed;
        }
        catch (PaymentOperationException)
        {
            throw;
        }
        catch (PayPalApiException ex)
        {
            var reason = BuildReason(ex);
            _logger.LogWarning(
                "Failed to renew stale authorization {AuthorizationId} for order {OrderId}: {Reason}",
                authorizationId,
                order.Id,
                reason);

            throw new PaymentOperationException(
                409,
                "AUTHORIZATION_NOT_RENEWABLE",
                $"Order {order.Id} has a stale PayPal authorization {authorizationId} that could not be renewed ({reason}). The operator must cancel the order and ask the shopper to authorize a new payment before fulfilment.");
        }
    }

    private async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        Order order,
        string authorizationId,
        decimal amount,
        string currency,
        bool alreadyReauthorized,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _payPal.CaptureAuthorizationAsync(
                authorizationId,
                amount,
                currency,
                $"cap-{order.PaymentKey}-{order.CaptureAttempt}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (!alreadyReauthorized && IsStaleAuthorizationError(ex))
        {
            order.IncrementCaptureAttempt();
            var renewed = await ReauthorizeOrThrowAsync(order, authorizationId, amount, currency, cancellationToken);
            var newAuthorizationId = string.IsNullOrWhiteSpace(renewed.Id) ? authorizationId : renewed.Id;
            order.MarkReauthorized(
                newAuthorizationId,
                renewed.Status ?? "CREATED",
                PaymentAmounts.Normalize(renewed.Amount ?? amount, currency),
                renewed.ExpirationTime);
            await _db.SaveChangesAsync(cancellationToken);

            order.IncrementCaptureAttempt();
            try
            {
                return await _payPal.CaptureAuthorizationAsync(
                    newAuthorizationId,
                    amount,
                    currency,
                    $"cap-{order.PaymentKey}-{order.CaptureAttempt}",
                    cancellationToken);
            }
            catch (PayPalApiException retryEx) when (IsStaleAuthorizationError(retryEx))
            {
                throw new PaymentOperationException(
                    409,
                    "AUTHORIZATION_NOT_RENEWABLE",
                    $"Order {order.Id} has a stale PayPal authorization that could not be renewed for capture ({BuildReason(retryEx)}). The operator must cancel the order and ask the shopper to authorize a new payment.");
            }
            catch (PayPalApiException retryEx)
            {
                if (retryEx.StatusCode >= 400 && retryEx.StatusCode < 500)
                {
                    order.IncrementCaptureAttempt();
                    await _db.SaveChangesAsync(cancellationToken);
                }

                throw MapPayPalException(retryEx, "capture the payment");
            }
        }
        catch (PayPalApiException ex)
        {
            if (ex.StatusCode >= 400 && ex.StatusCode < 500)
            {
                order.IncrementCaptureAttempt();
                await _db.SaveChangesAsync(cancellationToken);
            }

            throw MapPayPalException(ex, "capture the payment");
        }
    }

    private static bool IsAuthorizationStale(PayPalAuthorizationResult authorization, DateTimeOffset now)
    {
        if (authorization.ExpirationTime.HasValue && authorization.ExpirationTime.Value <= now)
        {
            return true;
        }

        if (authorization.CreateTime.HasValue && now >= authorization.CreateTime.Value.AddDays(3))
        {
            return true;
        }

        return string.Equals(authorization.Status, "EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStaleAuthorizationError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {string.Join(" ", ex.Issues)}";
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("STALE", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("HONOR", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthorizationNonCapturableStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return string.Equals(status, "CAPTURED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthorizationFailureStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "EXPIRED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFailedRefundStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCardInput(PaymentCardInput? card)
    {
        return card is not null &&
               (!string.IsNullOrWhiteSpace(card.Number) ||
                !string.IsNullOrWhiteSpace(card.Expiry) ||
                !string.IsNullOrWhiteSpace(card.SecurityCode));
    }

    private static NormalizedCard NormalizeCard(PaymentCardInput card)
    {
        if (card is null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }

        if (string.IsNullOrWhiteSpace(card.Number))
        {
            throw new PaymentOperationException(400, "CARD_NUMBER_REQUIRED", "Card number is required.");
        }

        var number = new string(card.Number.Where(c => c >= '0' && c <= '9').ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_NUMBER", "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (string.IsNullOrWhiteSpace(card.SecurityCode))
        {
            throw new PaymentOperationException(400, "SECURITY_CODE_REQUIRED", "Card security code is required.");
        }

        var securityCode = new string(card.SecurityCode.Where(c => c >= '0' && c <= '9').ToArray());
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException(400, "INVALID_SECURITY_CODE", "Card security code must be 3 or 4 digits.");
        }

        var name = string.IsNullOrWhiteSpace(card.Name) ? "eShop Shopper" : card.Name.Trim();
        if (name.Length > 300)
        {
            throw new PaymentOperationException(400, "INVALID_CARDHOLDER_NAME", "Cardholder name is too long.");
        }

        var address = NormalizeBillingAddress(card.BillingAddress);
        return new NormalizedCard(number, expiry, securityCode, name, address);
    }

    private static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new PaymentOperationException(400, "EXPIRY_REQUIRED", "Card expiry is required.");
        }

        var value = expiry.Trim().Replace('/', '-');
        var parts = value.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            throw new PaymentOperationException(400, "INVALID_EXPIRY", "Card expiry must be in YYYY-MM format (for example 2030-12).");
        }

        int year;
        int month;
        if (parts[0].Length == 4 && parts[1].Length == 2)
        {
            year = ParseDigits(parts[0], "expiry");
            month = ParseDigits(parts[1], "expiry");
        }
        else if (parts[0].Length == 2 && parts[1].Length == 4)
        {
            month = ParseDigits(parts[0], "expiry");
            year = ParseDigits(parts[1], "expiry");
        }
        else if (parts[0].Length == 2 && parts[1].Length == 2)
        {
            month = ParseDigits(parts[0], "expiry");
            year = 2000 + ParseDigits(parts[1], "expiry");
        }
        else
        {
            throw new PaymentOperationException(400, "INVALID_EXPIRY", "Card expiry must be in YYYY-MM format (for example 2030-12).");
        }

        if (month < 1 || month > 12)
        {
            throw new PaymentOperationException(400, "INVALID_EXPIRY", "Card expiry month must be between 01 and 12.");
        }

        return $"{year:D4}-{month:D2}";
    }

    private static int ParseDigits(string value, string field)
    {
        if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var result))
        {
            throw new PaymentOperationException(400, $"INVALID_{field.ToUpperInvariant()}", $"Card {field} is invalid.");
        }

        return result;
    }

    private static PayPalAddress NormalizeBillingAddress(BillingAddressInput? address)
    {
        return new PayPalAddress
        {
            AddressLine1 = NonEmpty(address?.AddressLine1, "1 Main St"),
            AddressLine2 = string.IsNullOrWhiteSpace(address?.AddressLine2) ? null : address!.AddressLine2!.Trim(),
            AdminArea1 = NonEmpty(address?.State, "CA"),
            AdminArea2 = NonEmpty(address?.City, "San Jose"),
            PostalCode = NonEmpty(address?.PostalCode, "95131"),
            CountryCode = NormalizeCountryCode(address?.CountryCode)
        };
    }

    private static string NonEmpty(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static string NormalizeCountryCode(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return "US";
        }

        var trimmed = country.Trim();
        if (trimmed.Length == 2)
        {
            return trimmed.ToUpperInvariant();
        }

        return trimmed.ToLowerInvariant() switch
        {
            "united states" or "united states of america" or "usa" => "US",
            "united kingdom" or "uk" or "great britain" => "GB",
            "canada" => "CA",
            "australia" => "AU",
            "germany" => "DE",
            "france" => "FR",
            _ => "US"
        };
    }

    private static Address BuildAddress(ShippingAddressInput? input)
    {
        if (input is null)
        {
            return new Address("123 Main St.", "Kent", "OH", "United States", "44240");
        }

        var street = NonEmpty(input.Street, "123 Main St.");
        var city = NonEmpty(input.City, "Kent");
        var state = NonEmpty(input.State, "OH");
        var country = NonEmpty(input.Country, "United States");
        var zip = NonEmpty(input.ZipCode, "44240");

        if (street.Length > 180 || city.Length > 100 || state.Length > 60 || country.Length > 90 || zip.Length > 18)
        {
            throw new PaymentOperationException(400, "INVALID_SHIPPING_ADDRESS", "Shipping address fields exceed allowed lengths.");
        }

        return new Address(street, city, state, country, zip);
    }

    private static PaymentOperationException MapPayPalException(PayPalApiException ex, string operation)
    {
        var reason = BuildReason(ex);
        int statusCode;
        string code;

        if (ex.StatusCode == 401 || ex.StatusCode == 403)
        {
            statusCode = 502;
            code = "PAYPAL_AUTHENTICATION_FAILED";
        }
        else if (ex.StatusCode == 429)
        {
            statusCode = 503;
            code = "PAYPAL_RATE_LIMITED";
        }
        else if (ex.StatusCode >= 500)
        {
            statusCode = 502;
            code = "PAYPAL_UNAVAILABLE";
        }
        else if (ex.StatusCode == 404)
        {
            statusCode = 404;
            code = "PAYPAL_RESOURCE_NOT_FOUND";
        }
        else
        {
            statusCode = 422;
            code = "PAYPAL_REJECTED";
        }

        var text = $"{ex.ErrorName} {ex.Message} {string.Join(" ", ex.Issues)}";
        if (text.Contains("AUTHORIZATION", StringComparison.OrdinalIgnoreCase) &&
            (text.Contains("VOID", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("DENIED", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)))
        {
            statusCode = 409;
            code = "AUTHORIZATION_NOT_RENEWABLE";
            return new PaymentOperationException(
                statusCode,
                code,
                $"PayPal authorization for this order is no longer usable ({reason}). The operator must cancel the order and ask the shopper to authorize a new payment before fulfilment.");
        }

        return new PaymentOperationException(
            statusCode,
            code,
            $"PayPal could not {operation}: {reason}");
    }

    private static string BuildReason(PayPalApiException ex)
    {
        var issues = ex.Issues.Count > 0 ? string.Join("; ", ex.Issues) : null;
        var message = !string.IsNullOrWhiteSpace(issues)
            ? $"{ex.Message} [{issues}]"
            : ex.Message;

        if (!string.IsNullOrWhiteSpace(ex.DebugId))
        {
            message += $" (debug_id: {ex.DebugId})";
        }

        return message;
    }

    private static string CreatePayPalCustomerId(string ownerId)
    {
        var normalized = ownerId.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return "eshop-" + hex[..16];
    }

    private static string BuildRefundRequestId(string paymentKey, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"ref-{paymentKey}-{hex[..32]}";
    }

    private static string BuildCustomId(Order order) => $"eshop-{order.PaymentKey}";

    private static string BuildInvoiceId(Order order) => $"ES-{order.PaymentKey}";

    private static bool IsOrderInRange(
        Order order,
        IReadOnlyList<PaymentRefund> refunds,
        DateTimeOffset from,
        DateTimeOffset to)
    {
        if (IsWithin(order.OrderDate, from, to))
        {
            return true;
        }

        if (order.CapturedAt.HasValue && IsWithin(order.CapturedAt.Value, from, to))
        {
            return true;
        }

        return refunds.Any(r => IsWithin(r.CreatedAt, from, to));
    }

    private static bool IsWithin(DateTimeOffset value, DateTimeOffset from, DateTimeOffset to)
    {
        var utc = value.ToUniversalTime();
        return utc >= from.ToUniversalTime() && utc <= to.ToUniversalTime();
    }

    private static Order? FindMatchingOrder(
        PayPalTransactionRecord transaction,
        IReadOnlyList<Order> candidateOrders,
        Dictionary<int, List<PaymentRefund>> refundLookup)
    {
        foreach (var order in candidateOrders)
        {
            if (TransactionReferencesOrder(transaction, order, refundLookup))
            {
                return order;
            }
        }

        return null;
    }

    private static bool TransactionReferencesOrder(
        PayPalTransactionRecord transaction,
        Order order,
        Dictionary<int, List<PaymentRefund>> refundLookup)
    {
        var ids = new List<string?>();
        ids.Add(order.PayPalOrderId);
        ids.Add(order.PayPalAuthorizationId);
        ids.Add(order.PayPalCaptureId);
        if (refundLookup.TryGetValue(order.Id, out var refunds))
        {
            ids.AddRange(refunds.Select(r => r.PayPalRefundId));
        }

        var txIds = new[] { transaction.TransactionId, transaction.PayPalReferenceId };
        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)))
        {
            if (txIds.Any(t => string.Equals(t, id, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId) &&
            string.Equals(transaction.InvoiceId, BuildInvoiceId(order), StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(transaction.CustomField) &&
            string.Equals(transaction.CustomField, BuildCustomId(order), StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static SemaphoreSlim GetLock(string key)
    {
        return Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    }

    private sealed record NormalizedCard(
        string Number,
        string Expiry,
        string SecurityCode,
        string Name,
        PayPalAddress BillingAddress);
}
