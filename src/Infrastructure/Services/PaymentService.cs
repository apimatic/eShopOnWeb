using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Services.PayPal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPal;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPal,
        IOptions<PayPalOptions> options,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPal = payPal;
        _options = options.Value;
        _logger = logger;
    }

    private IQueryable<Order> OrdersWithDetails() =>
        _context.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds);

    private async Task<IDisposable> LockOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _disposed;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _semaphore.Release();
        }
    }

    private string GetCurrency()
    {
        var currency = _options.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentException(500, "PAYPAL_CURRENCY_MISSING", "PayPal:Currency is not configured.");
        }

        return currency.Trim().ToUpperInvariant();
    }

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItemModel> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        if (items == null || items.Count == 0)
        {
            throw new PaymentException(400, "ORDER_ITEMS_REQUIRED", "At least one order item is required.");
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentException(400, "INVALID_QUANTITY", "Order item quantities must be greater than zero.");
        }

        var catalogIds = items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalogItems = await _context.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var orderItems = new List<OrderItem>();
        foreach (var item in items)
        {
            var catalogItem = catalogItems.FirstOrDefault(c => c.Id == item.CatalogItemId);
            if (catalogItem == null)
            {
                throw new PaymentException(400, "CATALOG_ITEM_NOT_FOUND", $"Catalog item {item.CatalogItemId} was not found.");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, item.Quantity));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        order.SetCurrency(GetCurrency());
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderModel payment,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Captured
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            return order;
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled || order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentException(409, "ORDER_CANCELLED", "A cancelled order cannot be paid.");
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled)
        {
            throw new PaymentException(409, "ORDER_ALREADY_FULFILLED", "A fulfilled order cannot be paid again.");
        }

        if (payment == null)
        {
            throw new PaymentException(400, "PAYMENT_SOURCE_REQUIRED", "Card details or a saved payment method are required.");
        }

        PaymentMethod? savedCard = null;
        PayPalCardDetails? card = null;
        string? vaultId = null;
        string paymentMethodType;
        int? paymentMethodId = null;

        if (payment.PaymentMethodId.HasValue)
        {
            if (payment.Card != null)
            {
                throw new PaymentException(
                    400,
                    "MULTIPLE_PAYMENT_SOURCES",
                    "Specify either a saved payment method or card details, not both.");
            }

            savedCard = await _context.PaymentMethods
                .FirstOrDefaultAsync(p => p.Id == payment.PaymentMethodId.Value && p.BuyerId == buyerId, cancellationToken);
            if (savedCard == null)
            {
                throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
            }

            if (string.IsNullOrWhiteSpace(savedCard.CardId))
            {
                throw new PaymentException(409, "PAYMENT_METHOD_UNAVAILABLE", "Saved payment method is unavailable.");
            }

            vaultId = savedCard.CardId;
            paymentMethodType = "saved_card";
            paymentMethodId = savedCard.Id;
        }
        else if (payment.Card != null)
        {
            card = NormalizeCard(payment.Card);
            paymentMethodType = "card";
        }
        else
        {
            throw new PaymentException(400, "PAYMENT_SOURCE_REQUIRED", "Card details or a saved payment method are required.");
        }

        var amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
        {
            throw new PaymentException(400, "INVALID_ORDER_TOTAL", "Order total must be greater than zero.");
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;
        if (string.IsNullOrWhiteSpace(order.Currency))
        {
            order.SetCurrency(currency);
        }

        var attemptKey = $"eshop-pay-{order.Id}-{Guid.NewGuid():N}";
        var invoiceId = $"eshop-order-{order.Id}-{Guid.NewGuid():N}";

        try
        {
            var created = await _payPal.CreateOrderAsync(
                $"order-{order.Id}",
                amount,
                currency,
                invoiceId,
                invoiceId,
                attemptKey,
                card,
                vaultId,
                cancellationToken);

            order.BeginPaymentAttempt(created.OrderId, invoiceId, currency, attemptKey);

            var authorization = created.Authorization
                ?? await _payPal.AuthorizeOrderAsync(
                    created.OrderId,
                    card,
                    vaultId,
                    $"eshop-auth-{order.Id}-{Guid.NewGuid():N}",
                    cancellationToken);

            if (authorization.Amount.HasValue
                && decimal.Round(authorization.Amount.Value, 2, MidpointRounding.AwayFromZero) != amount)
            {
                throw new PaymentException(
                    502,
                    "AUTHORIZED_AMOUNT_MISMATCH",
                    $"PayPal authorized {authorization.Amount.Value:0.00} {authorization.Currency ?? currency} but the order total is {amount:0.00} {currency}.");
            }

            order.RecordAuthorization(
                authorization.AuthorizationId,
                authorization.Status ?? "CREATED",
                authorization.ExpiresAt,
                authorization.Amount ?? amount,
                paymentMethodType,
                paymentMethodId,
                authorization.CardLast4 ?? savedCard?.Last4,
                authorization.CardBrand ?? savedCard?.Brand,
                DateTimeOffset.UtcNow);

            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }
        catch (PayPalApiException ex)
        {
            order.ClearPaymentAttempt();
            await _context.SaveChangesAsync(cancellationToken);
            throw MapPayPalException(ex, "authorize the payment");
        }
        catch (PaymentException)
        {
            order.ClearPaymentAttempt();
            await _context.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled
            && order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            return order;
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled || order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentException(409, "ORDER_CANCELLED", "A cancelled order cannot be fulfilled.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment)
        {
            throw new PaymentException(409, "ORDER_NOT_PAID", "The order has not been authorized and cannot be fulfilled.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            if (order.FulfilmentStatus != OrderFulfilmentStatus.Fulfilled)
            {
                order.RecordFulfilment(order.FulfilledAt ?? DateTimeOffset.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
            }

            return order;
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentException(409, "ORDER_NOT_AUTHORIZED", "The order has no active PayPal authorization to capture.");
        }

        var amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;
        var reauthorized = false;

        if (IsAuthorizationStale(order))
        {
            if (IsAuthorizationTerminal(order.AuthorizationStatus))
            {
                throw UnrenewableAuthorization(order, $"PayPal reports the authorization as {order.AuthorizationStatus}.");
            }

            await ReauthorizeOrThrowAsync(order, amount, currency, cancellationToken);
            reauthorized = true;
            await _context.SaveChangesAsync(cancellationToken);
        }

        PayPalCaptureResult capture;
        try
        {
            capture = await _payPal.CaptureAuthorizationAsync(
                order.AuthorizationId!,
                amount,
                currency,
                $"eshop-capture-{order.Id}-{order.AuthorizationId}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex) && !reauthorized)
        {
            await ReauthorizeOrThrowAsync(order, amount, currency, cancellationToken);
            reauthorized = true;
            await _context.SaveChangesAsync(cancellationToken);
            try
            {
                capture = await _payPal.CaptureAuthorizationAsync(
                    order.AuthorizationId!,
                    amount,
                    currency,
                    $"eshop-capture-{order.Id}-{order.AuthorizationId}",
                    cancellationToken);
            }
            catch (PayPalApiException retryEx)
            {
                if (IsExpiredAuthorizationError(retryEx))
                {
                    throw UnrenewableAuthorization(order, retryEx.Message);
                }

                throw MapPayPalException(retryEx, "capture the payment");
            }
        }
        catch (PayPalApiException ex)
        {
            if (IsExpiredAuthorizationError(ex))
            {
                throw UnrenewableAuthorization(order, ex.Message);
            }

            throw MapPayPalException(ex, "capture the payment");
        }

        var capturedAmount = decimal.Round(capture.CapturedAmount ?? amount, 2, MidpointRounding.AwayFromZero);
        var fee = decimal.Round(capture.PayPalFee ?? 0m, 2, MidpointRounding.AwayFromZero);
        var net = decimal.Round(capture.NetAmount ?? (capturedAmount - fee), 2, MidpointRounding.AwayFromZero);

        order.RecordCapture(
            capture.CaptureId,
            capture.Status ?? "COMPLETED",
            capturedAmount,
            fee,
            net,
            DateTimeOffset.UtcNow);

        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled || order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            return order;
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled
            || order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            throw new PaymentException(409, "ORDER_ALREADY_FULFILLED", "A fulfilled order cannot be cancelled.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment)
        {
            order.RecordCancellation(order.AuthorizationStatus, DateTimeOffset.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }

        if (order.PaymentStatus == OrderPaymentStatus.Authorized)
        {
            if (string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                throw new PaymentException(409, "ORDER_NOT_AUTHORIZED", "The order has no PayPal authorization to void.");
            }

            try
            {
                await _payPal.VoidAuthorizationAsync(
                    order.AuthorizationId!,
                    $"eshop-void-{order.Id}-{order.AuthorizationId}",
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                if (IsAlreadyVoidedError(ex) || IsExpiredAuthorizationError(ex))
                {
                    order.RecordCancellation(
                        IsExpiredAuthorizationError(ex) ? "EXPIRED" : "VOIDED",
                        DateTimeOffset.UtcNow);
                    await _context.SaveChangesAsync(cancellationToken);
                    return order;
                }

                throw MapPayPalException(ex, "void the authorization");
            }

            order.RecordCancellation("VOIDED", DateTimeOffset.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }

        throw new PaymentException(409, "ORDER_CANNOT_BE_CANCELLED", "The order cannot be cancelled in its current state.");
    }

    public async Task<RefundResult> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentException(400, "IDEMPOTENCY_KEY_REQUIRED", "A non-empty refund idempotency key is required.");
        }

        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await OrdersWithDetails().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        var existing = order.Refunds.FirstOrDefault(r =>
            string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing != null)
        {
            return new RefundResult(order, existing, alreadyExisted: true);
        }

        if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment)
        {
            throw new PaymentException(409, "ORDER_NOT_PAID", "The order has not been paid.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentException(409, "ORDER_CANCELLED", "A cancelled order cannot be refunded.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Authorized
            || order.FulfilmentStatus != OrderFulfilmentStatus.Fulfilled
            || string.IsNullOrWhiteSpace(order.CaptureId))
        {
            throw new PaymentException(409, "ORDER_NOT_FULFILLED", "Refunds are only allowed after the order has been fulfilled and the payment captured.");
        }

        var remaining = decimal.Round(order.RefundableAmount, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0)
        {
            throw new PaymentException(409, "ORDER_FULLY_REFUNDED", "The captured payment has already been fully refunded.");
        }

        decimal refundAmount;
        if (amount.HasValue)
        {
            if (amount.Value <= 0)
            {
                throw new PaymentException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
            }

            if (decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero) != amount.Value)
            {
                throw new PaymentException(400, "INVALID_REFUND_AMOUNT", "Refund amount may have at most two decimal places.");
            }

            refundAmount = amount.Value;
        }
        else
        {
            refundAmount = remaining;
        }

        if (refundAmount > remaining)
        {
            throw new PaymentException(
                422,
                "REFUND_EXCEEDS_CAPTURED_AMOUNT",
                $"Refund amount {refundAmount:0.00} exceeds the remaining refundable amount of {remaining:0.00} (captured {order.CapturedAmount ?? 0m:0.00}, already refunded {order.RefundedAmount:0.00}).");
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;
        var namespacedRequestId = $"eshop-refund-{order.CaptureId}-{idempotencyKey}";
        var payPalRequestId = namespacedRequestId.Length <= 108
            ? namespacedRequestId
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(namespacedRequestId))).ToLowerInvariant();

        PayPalRefundResult refundResult;
        try
        {
            refundResult = await _payPal.RefundCaptureAsync(
                order.CaptureId!,
                refundAmount,
                currency,
                payPalRequestId,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "refund the payment");
        }

        var recordedAmount = decimal.Round(refundResult.Amount ?? refundAmount, 2, MidpointRounding.AwayFromZero);
        var refund = order.RecordRefund(
            refundResult.RefundId,
            idempotencyKey,
            recordedAmount,
            refundResult.Currency ?? currency,
            refundResult.Status ?? "COMPLETED",
            DateTimeOffset.UtcNow);

        await _context.SaveChangesAsync(cancellationToken);
        return new RefundResult(order, refund, alreadyExisted: false);
    }

    public async Task<IReadOnlyList<Order>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        return await OrdersWithDetails()
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        return await _context.PaymentMethods
            .Where(p => p.BuyerId == buyerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string buyerId,
        CardDetailsModel card,
        string? alias,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        var normalized = NormalizeCard(card);
        PayPalPaymentTokenResult tokenResult;
        try
        {
            tokenResult = await _payPal.CreatePaymentTokenAsync(normalized, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "save the card");
        }

        var last4 = tokenResult.Last4 ?? normalized.Number[^4..];
        var brand = tokenResult.Brand ?? "CARD";
        var expiry = tokenResult.Expiry ?? normalized.Expiry;
        var cardholderName = tokenResult.CardholderName ?? normalized.CardholderName;
        var effectiveAlias = string.IsNullOrWhiteSpace(alias)
            ? $"{brand} ending {last4}"
            : alias.Trim();

        var paymentMethod = new PaymentMethod(
            buyerId,
            tokenResult.TokenId,
            last4,
            brand,
            expiry,
            cardholderName,
            effectiveAlias);

        _context.PaymentMethods.Add(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
        return paymentMethod;
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(p => p.Id == paymentMethodId && p.BuyerId == buyerId, cancellationToken);
        if (paymentMethod == null)
        {
            throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPal.DeletePaymentTokenAsync(paymentMethod.CardId!, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PayPal vault token deletion failed for local payment method {PaymentMethodId}; removing it locally.", paymentMethodId);
            }
        }

        _context.PaymentMethods.Remove(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationReport> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentException(400, "INVALID_DATE_RANGE", "'from' must be earlier than or equal to 'to'.");
        }

        IReadOnlyList<PayPalTransactionResult> transactions;
        try
        {
            transactions = await _payPal.ListTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "retrieve the transaction report");
        }

        var report = new ReconciliationReport
        {
            From = from,
            To = to,
            PaypalTransactions = transactions.Select(MapTransaction).ToList()
        };

        var orders = await OrdersWithDetails().ToListAsync(cancellationToken);
        var identifiersByOrder = orders.ToDictionary(
            o => o.Id,
            o => BuildOrderIdentifiers(o));

        var matchedTransactionIds = new HashSet<string>(StringComparer.Ordinal);
        var matchesByOrder = new Dictionary<int, List<string>>();
        var unmatchedPaypal = new List<PayPalTransactionRecord>();

        foreach (var transaction in report.PaypalTransactions)
        {
            var matchedOrderIds = identifiersByOrder
                .Where(kvp => MatchesAnyIdentifier(transaction, kvp.Value))
                .Select(kvp => kvp.Key)
                .ToList();

            if (matchedOrderIds.Count == 0)
            {
                unmatchedPaypal.Add(transaction);
                continue;
            }

            matchedTransactionIds.Add(transaction.TransactionId);
            foreach (var orderId in matchedOrderIds)
            {
                if (!matchesByOrder.TryGetValue(orderId, out var ids))
                {
                    ids = new List<string>();
                    matchesByOrder[orderId] = ids;
                }

                ids.Add(transaction.TransactionId);
            }
        }

        var includedOrders = orders
            .Where(o =>
                InRange(o.OrderDate, from, to)
                || InRange(o.PaidAt, from, to)
                || InRange(o.FulfilledAt, from, to)
                || InRange(o.RefundedAt, from, to)
                || InRange(o.CancelledAt, from, to)
                || matchesByOrder.ContainsKey(o.Id))
            .OrderBy(o => o.OrderDate)
            .ToList();

        report.EshopOrders = includedOrders.Select(MapOrder).ToList();
        report.Matched = matchesByOrder
            .OrderBy(kvp => kvp.Key)
            .Select(kvp => new ReconciliationMatch
            {
                OrderId = kvp.Key,
                TransactionIds = kvp.Value.Distinct(StringComparer.Ordinal).ToList()
            })
            .ToList();

        report.UnmatchedPaypalTransactions = unmatchedPaypal;
        report.UnmatchedEshopOrders = includedOrders
            .Where(o => !matchesByOrder.ContainsKey(o.Id))
            .Where(o => o.PaymentStatus is OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
            .Select(MapOrder)
            .ToList();

        report.Summary = new ReconciliationSummary
        {
            PaypalTransactionCount = report.PaypalTransactions.Count,
            EshopOrderCount = report.EshopOrders.Count,
            MatchedCount = report.Matched.Count,
            UnmatchedPaypalTransactionCount = report.UnmatchedPaypalTransactions.Count,
            UnmatchedEshopOrderCount = report.UnmatchedEshopOrders.Count
        };

        return report;
    }

    private static bool InRange(DateTimeOffset value, DateTimeOffset from, DateTimeOffset to) =>
        value >= from && value <= to;

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to) =>
        value.HasValue && InRange(value.Value, from, to);

    private static HashSet<string> BuildOrderIdentifiers(Order order)
    {
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        AddIfPresent(identifiers, order.PayPalOrderId);
        AddIfPresent(identifiers, order.AuthorizationId);
        AddIfPresent(identifiers, order.CaptureId);
        AddIfPresent(identifiers, order.InvoiceId);
        foreach (var refund in order.Refunds)
        {
            AddIfPresent(identifiers, refund.RefundId);
        }

        return identifiers;
    }

    private static void AddIfPresent(HashSet<string> set, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            set.Add(value);
        }
    }

    private static bool MatchesAnyIdentifier(PayPalTransactionRecord transaction, HashSet<string> identifiers)
    {
        if (identifiers.Count == 0)
        {
            return false;
        }

        return (!string.IsNullOrWhiteSpace(transaction.TransactionId) && identifiers.Contains(transaction.TransactionId))
            || (!string.IsNullOrWhiteSpace(transaction.ReferenceId) && identifiers.Contains(transaction.ReferenceId))
            || (!string.IsNullOrWhiteSpace(transaction.InvoiceId) && identifiers.Contains(transaction.InvoiceId))
            || (!string.IsNullOrWhiteSpace(transaction.CustomId) && identifiers.Contains(transaction.CustomId));
    }

    private static PayPalTransactionRecord MapTransaction(PayPalTransactionResult transaction) => new()
    {
        TransactionId = transaction.TransactionId,
        Status = transaction.Status,
        EventCode = transaction.EventCode,
        ReferenceId = transaction.ReferenceId,
        ReferenceType = transaction.ReferenceType,
        Amount = transaction.Amount,
        Currency = transaction.Currency,
        Fee = transaction.Fee,
        Net = transaction.Net,
        TransactionDate = transaction.TransactionDate,
        InvoiceId = transaction.InvoiceId,
        CustomId = transaction.CustomId,
        Subject = transaction.Subject,
        PayerEmail = transaction.PayerEmail
    };

    private static ReconciliationOrder MapOrder(Order order) => new()
    {
        OrderId = order.Id,
        BuyerId = order.BuyerId,
        OrderDate = order.OrderDate,
        Total = order.Total(),
        Currency = order.Currency,
        PaymentStatus = order.PaymentStatus.ToString(),
        FulfilmentStatus = order.FulfilmentStatus.ToString(),
        PaypalOrderId = order.PayPalOrderId,
        AuthorizationId = order.AuthorizationId,
        CaptureId = order.CaptureId,
        InvoiceId = order.InvoiceId,
        CapturedAmount = order.CapturedAmount,
        PaypalFee = order.PayPalFee,
        NetAmount = order.NetAmount,
        RefundedAmount = order.RefundedAmount,
        RefundIds = order.Refunds.Select(r => r.RefundId).ToList()
    };

    private static bool IsAuthorizationStale(Order order)
    {
        if (string.Equals(order.AuthorizationStatus, "EXPIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return order.AuthorizationExpiresAt.HasValue
            && order.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow;
    }

    private static bool IsAuthorizationTerminal(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "CAPTURED", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ReauthorizeOrThrowAsync(
        Order order,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var reauthorization = await _payPal.ReauthorizeAuthorizationAsync(
                order.AuthorizationId!,
                amount,
                currency,
                $"eshop-reauth-{order.Id}-{Guid.NewGuid():N}",
                cancellationToken);

            order.RecordReauthorization(
                reauthorization.AuthorizationId,
                reauthorization.Status ?? "CREATED",
                reauthorization.ExpiresAt);
        }
        catch (PayPalApiException ex)
        {
            throw UnrenewableAuthorization(order, ex.Message, ex);
        }
    }

    private static PaymentException UnrenewableAuthorization(Order order, string reason, Exception? inner = null) =>
        new(
            409,
            "AUTHORIZATION_NOT_RENEWABLE",
            $"The PayPal authorization for order {order.Id} has expired and can no longer be renewed ({reason}). The order was not captured. Collect a new payment from the shopper before fulfilling the order.",
            inner);

    private static bool IsExpiredAuthorizationError(PayPalApiException exception)
    {
        var text = $"{exception.ErrorName} {exception.Message} {string.Join(" ", exception.Issues)}";
        return text.Contains("AUTHORIZATION_EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("EXPIRED_AUTHORIZATION", StringComparison.OrdinalIgnoreCase)
            || text.Contains("expired", StringComparison.OrdinalIgnoreCase)
            || text.Contains("honor period", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedError(PayPalApiException exception)
    {
        var text = $"{exception.ErrorName} {exception.Message} {string.Join(" ", exception.Issues)}";
        return text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("already been voided", StringComparison.OrdinalIgnoreCase)
            || text.Contains("is voided", StringComparison.OrdinalIgnoreCase);
    }

    private static PaymentException MapPayPalException(PayPalApiException exception, string action)
    {
        var statusCode = exception.StatusCode switch
        {
            400 => 400,
            409 => 409,
            422 => 422,
            _ => 502
        };
        var code = !string.IsNullOrWhiteSpace(exception.ErrorName)
            ? exception.ErrorName
            : "PAYPAL_ERROR";
        return new PaymentException(
            statusCode,
            code,
            $"PayPal could not {action}: {exception.Message}",
            exception);
    }

    private static PayPalCardDetails NormalizeCard(CardDetailsModel model)
    {
        if (model == null)
        {
            throw new PaymentException(400, "CARD_DETAILS_REQUIRED", "Card details are required.");
        }

        if (string.IsNullOrWhiteSpace(model.Number))
        {
            throw new PaymentException(400, "CARD_NUMBER_REQUIRED", "Card number is required.");
        }

        var number = new string(model.Number.Where(char.IsDigit).ToArray());
        if (number.Length < 12 || number.Length > 19)
        {
            throw new PaymentException(400, "INVALID_CARD_NUMBER", "Card number is invalid.");
        }

        if (string.IsNullOrWhiteSpace(model.Expiry))
        {
            throw new PaymentException(400, "CARD_EXPIRY_REQUIRED", "Card expiry is required.");
        }

        var expiry = NormalizeExpiry(model.Expiry);
        var billingAddress = MapBillingAddress(model.BillingAddress);

        return new PayPalCardDetails
        {
            Number = number,
            Expiry = expiry,
            SecurityCode = string.IsNullOrWhiteSpace(model.SecurityCode) ? null : model.SecurityCode.Trim(),
            CardholderName = string.IsNullOrWhiteSpace(model.CardholderName) ? null : model.CardholderName.Trim(),
            BillingAddress = billingAddress
        };
    }

    private static string NormalizeExpiry(string raw)
    {
        var value = raw.Trim().Replace('/', '-');
        Match match;

        if ((match = Regex.Match(value, @"^(\d{4})-(\d{1,2})$")).Success)
        {
            var month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (month is >= 1 and <= 12)
            {
                return $"{match.Groups[1].Value}-{month:00}";
            }
        }

        if ((match = Regex.Match(value, @"^(\d{1,2})-(\d{4})$")).Success)
        {
            var month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            if (month is >= 1 and <= 12)
            {
                return $"{match.Groups[2].Value}-{month:00}";
            }
        }

        if ((match = Regex.Match(value, @"^(\d{1,2})-(\d{2})$")).Success)
        {
            var month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            if (month is >= 1 and <= 12)
            {
                return $"20{match.Groups[2].Value}-{month:00}";
            }
        }

        if ((match = Regex.Match(value, @"^(\d{4})(\d{2})$")).Success)
        {
            var month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (month is >= 1 and <= 12)
            {
                return $"{match.Groups[1].Value}-{month:00}";
            }
        }

        if ((match = Regex.Match(value, @"^(\d{2})(\d{2})$")).Success)
        {
            var month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            if (month is >= 1 and <= 12)
            {
                return $"20{match.Groups[2].Value}-{month:00}";
            }
        }

        throw new PaymentException(400, "INVALID_CARD_EXPIRY", "Card expiry must be in YYYY-MM format.");
    }

    private static PayPalCardBillingAddress? MapBillingAddress(CardBillingAddressModel? address)
    {
        if (address == null)
        {
            return null;
        }

        var mapped = new PayPalCardBillingAddress
        {
            AddressLine1 = TrimToNull(address.AddressLine1),
            AddressLine2 = TrimToNull(address.AddressLine2),
            City = TrimToNull(address.City),
            State = TrimToNull(address.State),
            PostalCode = TrimToNull(address.PostalCode),
            CountryCode = TrimToNull(address.CountryCode)?.ToUpperInvariant()
        };

        if (mapped.AddressLine1 == null
            && mapped.AddressLine2 == null
            && mapped.City == null
            && mapped.State == null
            && mapped.PostalCode == null
            && mapped.CountryCode == null)
        {
            return null;
        }

        mapped.CountryCode ??= "US";
        return mapped;
    }

    private static string? TrimToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
