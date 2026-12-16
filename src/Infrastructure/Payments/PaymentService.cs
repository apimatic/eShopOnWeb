using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private readonly CatalogContext _context;
    private readonly IPayPalGateway _payPal;
    private readonly IKeyedLockProvider _locks;
    private readonly IUriComposer _uriComposer;
    private readonly IAppLogger<PaymentService> _logger;
    private readonly PayPalOptions _options;

    public PaymentService(
        CatalogContext context,
        IPayPalGateway payPal,
        IKeyedLockProvider locks,
        IUriComposer uriComposer,
        IAppLogger<PaymentService> logger,
        IOptions<PayPalOptions> options)
    {
        _context = context;
        _payPal = payPal;
        _locks = locks;
        _uriComposer = uriComposer;
        _logger = logger;
        _options = options.Value;
    }

    public async Task<Order> CreateOrderAsync(
        string shopperId,
        IReadOnlyList<OrderItemRequest> items,
        Address? shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new BusinessRuleException("A signed-in shopper is required to create an order.");
        }

        if (items == null || items.Count == 0)
        {
            throw new BusinessRuleException("An order must contain at least one item.");
        }

        var grouped = new Dictionary<int, int>();
        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new BusinessRuleException("Catalog item ids must be positive.");
            }
            if (item.Quantity <= 0)
            {
                throw new BusinessRuleException("Item quantities must be greater than zero.");
            }

            grouped[item.CatalogItemId] = grouped.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var catalogItemIds = grouped.Keys.ToArray();
        var catalogItems = await _context.CatalogItems
            .Where(c => catalogItemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missing = catalogItemIds.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
        {
            throw new EntityNotFoundException($"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var entry in grouped)
        {
            var catalogItem = catalogItems.First(c => c.Id == entry.Key);
            var itemOrdered = new CatalogItemOrdered(
                catalogItem.Id,
                catalogItem.Name,
                _uriComposer.ComposePicUri(catalogItem.PictureUri));
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, entry.Value));
        }

        var address = shippingAddress ?? new Address("1 Main St", "San Jose", "CA", "US", "95131");
        var order = new Order(shopperId, address, orderItems);
        order.SetCurrency(GetCurrency());

        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<IReadOnlyList<Order>> GetOrdersAsync(
        string shopperId,
        CancellationToken cancellationToken = default)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.BuyerId == shopperId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<Order> PayOrderAsync(
        string shopperId,
        int orderId,
        PaymentRequest payment,
        CancellationToken cancellationToken = default)
    {
        await using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, shopperId, StringComparison.Ordinal))
        {
            throw new EntityNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status != OrderStatus.AwaitingPayment)
        {
            if (order.Status == OrderStatus.Cancelled)
            {
                throw new StateConflictException($"Order {orderId} is cancelled and cannot be paid.");
            }

            // Payment operations are idempotent: a repeated pay call returns the existing authorization/payment.
            return order;
        }

        if (payment == null)
        {
            throw new BusinessRuleException("Payment details are required.");
        }

        if (payment.PaymentMethodId.HasValue && payment.Card != null)
        {
            throw new BusinessRuleException("Provide either a saved paymentMethodId or card details, not both.");
        }

        if (!payment.PaymentMethodId.HasValue && payment.Card == null)
        {
            throw new BusinessRuleException("Provide card details or a saved paymentMethodId.");
        }

        string? vaultId = null;
        CardDetails? normalizedCard = null;

        if (payment.PaymentMethodId.HasValue)
        {
            var savedCard = await _context.PaymentMethods
                .FirstOrDefaultAsync(p => p.Id == payment.PaymentMethodId.Value, cancellationToken);
            if (savedCard == null || !string.Equals(savedCard.ShopperId, shopperId, StringComparison.Ordinal))
            {
                throw new EntityNotFoundException($"Saved payment method {payment.PaymentMethodId.Value} was not found.");
            }

            if (string.IsNullOrWhiteSpace(savedCard.CardId))
            {
                throw new StateConflictException($"Saved payment method {savedCard.Id} is no longer usable.");
            }

            vaultId = savedCard.CardId;
        }
        else
        {
            normalizedCard = NormalizeCard(payment.Card!);
        }

        var amount = order.Total();
        if (amount <= 0m)
        {
            throw new BusinessRuleException("Order total must be greater than zero.");
        }

        var currency = GetCurrency();
        order.SetCurrency(currency);
        order.EnsurePaymentReference();

        try
        {
            var authorization = await _payPal.AuthorizeAsync(
                order.PayPalOrderId,
                order.Id,
                order.PaymentReference,
                amount,
                currency,
                normalizedCard,
                vaultId,
                $"eshop-{order.PaymentReference}-pay",
                cancellationToken);

            if (!string.IsNullOrWhiteSpace(authorization.PayerActionUrl)
                || string.Equals(authorization.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentProcessingException(
                    "PayPal requires shopper approval in a browser (payer action/3-D Secure challenge). Browser approval is not supported by this API.");
            }

            if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
            {
                throw new PaymentProcessingException("PayPal did not return an authorization id.");
            }

            order.MarkAuthorized(
                authorization.PayPalOrderId,
                authorization.AuthorizationId,
                authorization.Status,
                authorization.ExpiresAt,
                authorization.CardBrand,
                authorization.CardLast4,
                payment.PaymentMethodId,
                DateTimeOffset.UtcNow);

            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }
        catch (PayPalApiException ex)
        {
            order.RecordPaymentFailure(ex.Message);
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentProcessingException(
                $"PayPal could not authorize the payment for order {orderId}: {ex.Message}",
                ex.StatusCode,
                ex.Issues.FirstOrDefault(),
                ex.DebugId,
                ex);
        }
    }

    public async Task<Order> FulfilOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default)
    {
        await using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new EntityNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Fulfilled
            || order.Status == OrderStatus.PartiallyRefunded
            || order.Status == OrderStatus.Refunded)
        {
            return order;
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new StateConflictException($"Order {orderId} is cancelled and cannot be fulfilled.");
        }

        if (order.Status != OrderStatus.Authorized || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new StateConflictException($"Order {orderId} has no authorized payment to capture (status: {order.Status}).");
        }

        var authorizationId = order.PayPalAuthorizationId;
        var amount = order.Total();
        var currency = order.Currency ?? GetCurrency();
        var now = DateTimeOffset.UtcNow;
        var renewed = false;
        order.EnsurePaymentReference();

        try
        {
            var current = await _payPal.GetAuthorizationAsync(authorizationId, cancellationToken);
            if (current != null)
            {
                authorizationId = string.IsNullOrWhiteSpace(current.AuthorizationId) ? authorizationId : current.AuthorizationId;
                order.UpdateAuthorizationState(authorizationId, current.Status, current.ExpiresAt);
                await _context.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is PayPalApiException or PaymentProcessingException)
        {
            _logger.LogWarning("Could not refresh PayPal authorization {AuthorizationId} before capture; using stored state. Error: {Error}", authorizationId, ex.Message);
        }

        if (string.Equals(order.AuthorizationStatus, "EXPIRED", StringComparison.OrdinalIgnoreCase)
            || (order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= now))
        {
            await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
            authorizationId = order.PayPalAuthorizationId!;
            renewed = true;
        }
        else if (string.Equals(order.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(order.AuthorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new StateConflictException(
                $"Order {orderId} authorization is {order.AuthorizationStatus} and cannot be captured. The shopper must pay again.");
        }

        PayPalCaptureInfo capture;
        try
        {
            capture = await _payPal.CaptureAuthorizationAsync(
                authorizationId,
                amount,
                currency,
                $"eshop-{order.PaymentReference}-capture",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.IsExpiredAuthorization && !renewed)
        {
            await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
            authorizationId = order.PayPalAuthorizationId!;

            try
            {
                capture = await _payPal.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    currency,
                    $"eshop-{order.PaymentReference}-capture-renewed",
                    cancellationToken);
            }
            catch (PayPalApiException retryEx)
            {
                throw BuildCaptureConflict(orderId, authorizationId, retryEx);
            }
        }
        catch (PayPalApiException ex) when (ex.IsExpiredAuthorization)
        {
            throw new AuthorizationExpiredException(
                $"Authorization {authorizationId} for order {orderId} has expired and cannot be renewed. Cancel the order and ask the shopper to pay again.");
        }
        catch (PayPalApiException ex)
        {
            throw BuildCaptureConflict(orderId, authorizationId, ex);
        }

        if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(capture.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            throw new StateConflictException(
                $"PayPal capture for order {orderId} returned status {capture.Status} and cannot be treated as fulfilled.");
        }

        order.MarkFulfilled(
            capture.CaptureId,
            capture.Status,
            capture.CapturedAmount,
            capture.PayPalFee,
            capture.NetAmount,
            DateTimeOffset.UtcNow);

        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<Order> CancelOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default)
    {
        await using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new EntityNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return order;
        }

        if (order.Status == OrderStatus.Fulfilled
            || order.Status == OrderStatus.PartiallyRefunded
            || order.Status == OrderStatus.Refunded)
        {
            throw new StateConflictException($"Order {orderId} has already been fulfilled and cannot be cancelled.");
        }

        if (order.Status == OrderStatus.Authorized && !string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            order.EnsurePaymentReference();
            try
            {
                await _payPal.VoidAuthorizationAsync(
                    order.PayPalAuthorizationId,
                    $"eshop-{order.PaymentReference}-void",
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                var refreshed = await _payPal.GetAuthorizationAsync(order.PayPalAuthorizationId, cancellationToken);
                if (refreshed != null && string.Equals(refreshed.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    // Already voided at PayPal.
                }
                else if (ex.Issues.Any(i => i.Contains("PREVIOUSLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                    || (refreshed != null && refreshed.Status != null && refreshed.Status.Contains("CAPTURED", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new StateConflictException($"Order {orderId} has already been captured and cannot be cancelled.");
                }
                else
                {
                    throw new StateConflictException($"PayPal could not void authorization {order.PayPalAuthorizationId} for order {orderId}: {ex.Message}");
                }
            }

            order.MarkCancelled("VOIDED", DateTimeOffset.UtcNow);
        }
        else
        {
            order.MarkCancelled("NONE", DateTimeOffset.UtcNow);
        }

        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<PaymentRefund> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default)
    {
        await using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new EntityNotFoundException($"Order {orderId} was not found.");
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new BusinessRuleException("A caller-supplied idempotency key is required for refunds.");
        }

        var existing = await _context.PaymentRefunds
            .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        if (order.Status != OrderStatus.Fulfilled
            && order.Status != OrderStatus.PartiallyRefunded
            && order.Status != OrderStatus.Refunded)
        {
            throw new StateConflictException($"Order {orderId} has not been fulfilled/captured and cannot be refunded (status: {order.Status}).");
        }

        if (string.IsNullOrWhiteSpace(order.PayPalCaptureId))
        {
            throw new StateConflictException($"Order {orderId} has no captured payment to refund.");
        }

        var capturedAmount = order.CapturedAmount ?? 0m;
        if (capturedAmount <= 0m)
        {
            throw new StateConflictException($"Order {orderId} has no captured amount to refund.");
        }

        var remaining = capturedAmount - order.RefundedAmount;
        if (remaining <= 0m)
        {
            throw new StateConflictException($"Order {orderId} has already been fully refunded.");
        }

        decimal refundAmount;
        decimal? gatewayAmount;
        if (amount.HasValue)
        {
            if (amount.Value <= 0m)
            {
                throw new BusinessRuleException("Refund amount must be greater than zero.");
            }

            refundAmount = decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero);
            if (refundAmount > remaining)
            {
                throw new StateConflictException(
                    $"Refund amount {refundAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount "
                    + $"{remaining.ToString("0.00", CultureInfo.InvariantCulture)} for order {orderId}.");
            }
            gatewayAmount = refundAmount;
        }
        else
        {
            refundAmount = remaining;
            gatewayAmount = null;
        }

        var currency = order.Currency ?? GetCurrency();
        order.EnsurePaymentReference();
        PayPalRefundInfo refundInfo;
        try
        {
            refundInfo = await _payPal.RefundCaptureAsync(
                order.PayPalCaptureId,
                gatewayAmount,
                currency,
                idempotencyKey,
                BuildPayPalCustomId(order),
                note,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            if (ex.Issues.Any(i => i.Contains("REFUND_AMOUNT_EXCEEDED", StringComparison.OrdinalIgnoreCase)))
            {
                throw new StateConflictException(
                    $"Refund amount exceeds the amount remaining on the PayPal capture for order {orderId}: {ex.Message}");
            }

            throw new PaymentProcessingException(
                $"PayPal could not refund order {orderId}: {ex.Message}",
                ex.StatusCode,
                ex.Issues.FirstOrDefault(),
                ex.DebugId,
                ex);
        }

        var actualAmount = refundInfo.Amount > 0m ? refundInfo.Amount : refundAmount;
        var refund = new PaymentRefund(
            order.Id,
            refundInfo.RefundId,
            actualAmount,
            string.IsNullOrWhiteSpace(refundInfo.Currency) ? currency : refundInfo.Currency,
            refundInfo.Status,
            idempotencyKey,
            refundInfo.PayPalFee,
            refundInfo.NetAmount,
            note,
            DateTimeOffset.UtcNow);

        _context.PaymentRefunds.Add(refund);
        order.ApplyRefund(actualAmount, null);
        await _context.SaveChangesAsync(cancellationToken);
        return refund;
    }

    public async Task<IReadOnlyList<PaymentRefund>> GetRefundsAsync(
        int orderId,
        CancellationToken cancellationToken = default)
    {
        return await _context.PaymentRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string shopperId,
        CardDetails card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new BusinessRuleException("A signed-in shopper is required to save a payment method.");
        }

        var normalized = NormalizeCard(card);
        var token = await _payPal.CreatePaymentTokenAsync(
            normalized,
            shopperId,
            $"eshop-card-{Guid.NewGuid():N}",
            cancellationToken);

        ParseExpiry(normalized.Expiry, out var expiryMonth, out var expiryYear);
        var last4 = !string.IsNullOrWhiteSpace(token.Last4)
            ? token.Last4
            : normalized.CardNumber[^Math.Min(4, normalized.CardNumber.Length)..];
        var brand = token.Brand;
        var alias = string.IsNullOrWhiteSpace(brand)
            ? $"Card ending in {last4}"
            : $"{brand} ending in {last4}";

        var paymentMethod = new PaymentMethod(
            shopperId,
            token.TokenId,
            alias,
            last4,
            brand,
            token.ExpiryMonth ?? expiryMonth,
            token.ExpiryYear ?? expiryYear,
            DateTimeOffset.UtcNow);

        _context.PaymentMethods.Add(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(
        string shopperId,
        CancellationToken cancellationToken = default)
    {
        return await _context.PaymentMethods
            .Where(p => p.ShopperId == shopperId)
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> DeletePaymentMethodAsync(
        string shopperId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(p => p.Id == paymentMethodId, cancellationToken);

        if (paymentMethod == null || !string.Equals(paymentMethod.ShopperId, shopperId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPal.DeletePaymentTokenAsync(paymentMethod.CardId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "PayPal delete payment token for saved payment method {PaymentMethodId} failed; removing local record. Error: {Error}",
                    paymentMethodId,
                    ex.Message);
            }
        }

        _context.PaymentMethods.Remove(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<ReconciliationReport> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new BusinessRuleException("The reconciliation 'from' date must be on or before the 'to' date.");
        }

        var transactions = await _payPal.ListTransactionsAsync(from, to, cancellationToken);
        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .ToListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var ordersByPayPalOrderId = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        var ordersByAuthorizationId = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        var ordersByCaptureId = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        var ordersByPayPalCustomId = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            if (!string.IsNullOrWhiteSpace(order.PayPalOrderId)) ordersByPayPalOrderId[order.PayPalOrderId] = order;
            if (!string.IsNullOrWhiteSpace(order.PayPalAuthorizationId)) ordersByAuthorizationId[order.PayPalAuthorizationId] = order;
            if (!string.IsNullOrWhiteSpace(order.PayPalCaptureId)) ordersByCaptureId[order.PayPalCaptureId] = order;
            ordersByPayPalCustomId[BuildPayPalCustomId(order)] = order;
        }

        var matched = new List<ReconciliationMatch>();
        var unmatchedPayPal = new List<PayPalTransactionRecord>();
        var matchedTransactionIdsByOrder = new Dictionary<int, List<string>>();

        foreach (var transaction in transactions)
        {
            var order = FindOrderForTransaction(
                transaction,
                ordersById,
                ordersByPayPalOrderId,
                ordersByAuthorizationId,
                ordersByCaptureId,
                ordersByPayPalCustomId);

            if (order == null)
            {
                unmatchedPayPal.Add(transaction);
                continue;
            }

            matched.Add(new ReconciliationMatch
            {
                OrderId = order.Id,
                OrderStatus = order.Status.ToString(),
                TransactionId = transaction.TransactionId,
                EventCode = transaction.EventCode,
                TransactionStatus = transaction.Status,
                Amount = transaction.Amount,
                Currency = transaction.Currency
            });

            if (!matchedTransactionIdsByOrder.TryGetValue(order.Id, out var ids))
            {
                ids = new List<string>();
                matchedTransactionIdsByOrder[order.Id] = ids;
            }
            ids.Add(transaction.TransactionId);
        }

        var relevantOrders = orders.Where(o => IsOrderInRange(o, from, to) || matchedTransactionIdsByOrder.ContainsKey(o.Id)).ToList();

        var reconciliationOrders = relevantOrders
            .Select(o => ToReconciliationOrder(o, matchedTransactionIdsByOrder.TryGetValue(o.Id, out var ids) ? ids : new List<string>()))
            .ToList();

        var unmatchedOrders = relevantOrders
            .Where(o => HasPaymentActivity(o)
                && (!matchedTransactionIdsByOrder.TryGetValue(o.Id, out var ids) || ids.Count == 0))
            .Select(o => ToReconciliationOrder(o, Array.Empty<string>()))
            .ToList();

        return new ReconciliationReport
        {
            From = from,
            To = to,
            Transactions = transactions,
            Matched = matched,
            UnmatchedPayPalTransactions = unmatchedPayPal,
            UnmatchedOrders = unmatchedOrders,
            Orders = reconciliationOrders
        };
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task RenewAuthorizationAsync(Order order, decimal amount, string currency, CancellationToken cancellationToken)
    {
        order.EnsurePaymentReference();
        try
        {
            var renewed = await _payPal.ReauthorizeAsync(
                order.PayPalAuthorizationId!,
                amount,
                currency,
                $"eshop-{order.PaymentReference}-reauthorize",
                cancellationToken);

            order.MarkAuthorizationRenewed(
                renewed.AuthorizationId,
                renewed.Status,
                renewed.ExpiresAt,
                DateTimeOffset.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is PayPalApiException or PaymentProcessingException)
        {
            var detail = ex is PayPalApiException payPalEx
                ? $"{payPalEx.Message} (issues: {string.Join(", ", payPalEx.Issues)})"
                : ex.Message;

            throw new AuthorizationExpiredException(
                $"Authorization {order.PayPalAuthorizationId} for order {order.Id} has expired and cannot be renewed: {detail}. "
                + "The authorization can no longer be captured; cancel the order and ask the shopper to pay again.");
        }
    }

    private static StateConflictException BuildCaptureConflict(int orderId, string authorizationId, PayPalApiException ex)
    {
        var issues = ex.Issues.Count > 0 ? $" (issues: {string.Join(", ", ex.Issues)})" : string.Empty;
        return new StateConflictException(
            $"PayPal could not capture authorization {authorizationId} for order {orderId}: {ex.Message}{issues}");
    }

    private string GetCurrency()
    {
        var currency = _options.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            currency = _payPal.Currency;
        }
        return string.IsNullOrWhiteSpace(currency) ? "USD" : currency;
    }

    private static CardDetails NormalizeCard(CardDetails? card)
    {
        if (card == null)
        {
            throw new BusinessRuleException("Card details are required.");
        }

        var name = card.CardholderName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BusinessRuleException("Cardholder name is required.");
        }

        var number = OnlyDigits(card.CardNumber);
        if (number.Length < 13 || number.Length > 19)
        {
            throw new BusinessRuleException("Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        var securityCode = OnlyDigits(card.SecurityCode);
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new BusinessRuleException("Card security code must contain 3 or 4 digits.");
        }

        var address = card.BillingAddress ?? new BillingAddress();
        var normalizedAddress = new BillingAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(address.AddressLine1) ? "1 Main St" : address.AddressLine1.Trim(),
            AddressLine2 = string.IsNullOrWhiteSpace(address.AddressLine2) ? null : address.AddressLine2.Trim(),
            City = string.IsNullOrWhiteSpace(address.City) ? "San Jose" : address.City.Trim(),
            State = string.IsNullOrWhiteSpace(address.State) ? "CA" : address.State.Trim(),
            PostalCode = string.IsNullOrWhiteSpace(address.PostalCode) ? "95131" : address.PostalCode.Trim(),
            CountryCode = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode.Trim().ToUpperInvariant()
        };

        return new CardDetails
        {
            CardholderName = name,
            CardNumber = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = normalizedAddress
        };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new BusinessRuleException("Card expiry is required.");
        }

        var cleaned = expiry.Trim().Replace(" ", string.Empty);
        var parts = cleaned.Split(new[] { '/', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            throw new BusinessRuleException("Card expiry must be in YYYY-MM or MM/YY format.");
        }

        int month;
        int year;
        if (parts[0].Length == 4)
        {
            if (!int.TryParse(parts[0], out year) || !int.TryParse(parts[1], out month))
            {
                throw new BusinessRuleException("Card expiry is invalid.");
            }
        }
        else
        {
            if (!int.TryParse(parts[0], out month) || !int.TryParse(parts[1], out year))
            {
                throw new BusinessRuleException("Card expiry is invalid.");
            }
            if (year < 100)
            {
                year += 2000;
            }
        }

        if (month < 1 || month > 12 || year < 2000 || year > 9999)
        {
            throw new BusinessRuleException("Card expiry is invalid.");
        }

        var now = DateTimeOffset.UtcNow;
        var expiryEnd = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        if (expiryEnd <= now)
        {
            throw new BusinessRuleException("Card expiry must be in the future.");
        }

        return $"{year:0000}-{month:00}";
    }

    private static void ParseExpiry(string? expiry, out int? month, out int? year)
    {
        month = null;
        year = null;
        if (string.IsNullOrWhiteSpace(expiry))
        {
            return;
        }

        var parts = expiry.Split('-');
        if (parts.Length >= 2 && int.TryParse(parts[0], out var y) && int.TryParse(parts[1], out var m))
        {
            year = y;
            month = m;
        }
    }

    private static string OnlyDigits(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsDigit(c))
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static Order? FindOrderForTransaction(
        PayPalTransactionRecord transaction,
        Dictionary<int, Order> ordersById,
        Dictionary<string, Order> ordersByPayPalOrderId,
        Dictionary<string, Order> ordersByAuthorizationId,
        Dictionary<string, Order> ordersByCaptureId,
        Dictionary<string, Order> ordersByPayPalCustomId)
    {
        if (!string.IsNullOrWhiteSpace(transaction.CustomId)
            && ordersByPayPalCustomId.TryGetValue(transaction.CustomId, out var customOrder))
        {
            return customOrder;
        }

        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId)
            && ordersByPayPalCustomId.TryGetValue(transaction.InvoiceId, out var invoiceOrder))
        {
            return invoiceOrder;
        }

        if (!string.IsNullOrWhiteSpace(transaction.CustomId)
            && int.TryParse(transaction.CustomId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyCustomOrderId)
            && ordersById.TryGetValue(legacyCustomOrderId, out var legacyCustomOrder)
            && IsTransactionInOrderWindow(transaction, legacyCustomOrder))
        {
            return legacyCustomOrder;
        }

        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId)
            && transaction.InvoiceId.StartsWith("ESHOP-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(transaction.InvoiceId.Substring("ESHOP-".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyInvoiceOrderId)
            && ordersById.TryGetValue(legacyInvoiceOrderId, out var legacyInvoiceOrder)
            && IsTransactionInOrderWindow(transaction, legacyInvoiceOrder))
        {
            return legacyInvoiceOrder;
        }

        if (!string.IsNullOrWhiteSpace(transaction.TransactionId))
        {
            if (ordersByPayPalOrderId.TryGetValue(transaction.TransactionId, out var byOrder)) return byOrder;
            if (ordersByAuthorizationId.TryGetValue(transaction.TransactionId, out var byAuth)) return byAuth;
            if (ordersByCaptureId.TryGetValue(transaction.TransactionId, out var byCapture)) return byCapture;
        }

        if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId))
        {
            if (ordersByPayPalOrderId.TryGetValue(transaction.PayPalReferenceId, out var byOrder)) return byOrder;
            if (ordersByAuthorizationId.TryGetValue(transaction.PayPalReferenceId, out var byAuth)) return byAuth;
            if (ordersByCaptureId.TryGetValue(transaction.PayPalReferenceId, out var byCapture)) return byCapture;
        }

        return null;
    }

    private static string BuildPayPalCustomId(Order order)
    {
        var reference = string.IsNullOrWhiteSpace(order.PaymentReference)
            ? order.Id.ToString(CultureInfo.InvariantCulture)
            : order.PaymentReference;
        return $"ESHOP-{order.Id}-{reference}";
    }

    private static bool IsTransactionInOrderWindow(PayPalTransactionRecord transaction, Order order)
    {
        if (!transaction.InitiationDate.HasValue)
        {
            return false;
        }

        var start = order.OrderDate.AddMinutes(-5);
        var end = order.OrderDate.AddDays(31);
        return transaction.InitiationDate.Value >= start && transaction.InitiationDate.Value <= end;
    }

    private static bool IsOrderInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        return IsInRange(order.OrderDate, from, to)
            || IsInRange(order.AuthorizedAt, from, to)
            || IsInRange(order.FulfilledAt, from, to)
            || IsInRange(order.CancelledAt, from, to);
    }

    private static bool IsInRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value >= from && value.Value <= to;
    }

    private static bool HasPaymentActivity(Order order)
    {
        return order.Status != OrderStatus.AwaitingPayment
            || !string.IsNullOrWhiteSpace(order.PayPalOrderId)
            || !string.IsNullOrWhiteSpace(order.PayPalAuthorizationId)
            || !string.IsNullOrWhiteSpace(order.PayPalCaptureId);
    }

    private static ReconciliationOrder ToReconciliationOrder(Order order, IReadOnlyList<string> matchedTransactionIds)
    {
        return new ReconciliationOrder
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            Total = order.Total(),
            Currency = order.Currency,
            OrderDate = order.OrderDate,
            PayPalOrderId = order.PayPalOrderId,
            PayPalAuthorizationId = order.PayPalAuthorizationId,
            PayPalCaptureId = order.PayPalCaptureId,
            CapturedAmount = order.CapturedAmount,
            RefundedAmount = order.RefundedAmount,
            MatchedTransactionIds = matchedTransactionIds
        };
    }
}
