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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> OperationLocks = new();

    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPal;
    private readonly IOptionsMonitor<PayPalOptions> _options;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPal,
        IOptionsMonitor<PayPalOptions> options,
        IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPal = payPal;
        _options = options;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    private static SemaphoreSlim GetLock(string key) => OperationLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    private string GetCurrency()
    {
        var currency = _options.CurrentValue.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentOperationException("PayPal currency is not configured.", 500, "PAYPAL_CONFIGURATION");
        }
        return currency.Trim();
    }

    private static string RequireUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new PaymentOperationException("A signed-in shopper is required.", 401, "UNAUTHENTICATED");
        }
        return userId.Trim();
    }

    public async Task<Order> CreateOrderAsync(
        string userId,
        IReadOnlyList<OrderItemInput> items,
        Address? shippingAddress,
        CancellationToken cancellationToken = default)
    {
        userId = RequireUserId(userId);
        if (items == null || items.Count == 0)
        {
            throw new PaymentOperationException("At least one catalog item is required.", 400, "EMPTY_ORDER");
        }

        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0 || item.Quantity <= 0)
            {
                throw new PaymentOperationException("Each order item requires a valid catalog item id and a positive quantity.", 400, "INVALID_ORDER_ITEM");
            }
        }

        var itemIds = items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => itemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var orderItems = new List<OrderItem>();
        foreach (var item in items)
        {
            var catalogItem = catalogItems.FirstOrDefault(c => c.Id == item.CatalogItemId);
            if (catalogItem == null)
            {
                throw new PaymentOperationException($"Catalog item {item.CatalogItemId} was not found.", 400, "CATALOG_ITEM_NOT_FOUND");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, item.Quantity));
        }

        var address = shippingAddress ?? new Address("2211 N First Street", "San Jose", "CA", "US", "95131");
        var order = new Order(userId, address, orderItems);
        order.SetCurrency(GetCurrency());

        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<Order> PayOrderAsync(
        string userId,
        int orderId,
        PayOrderInput input,
        CancellationToken cancellationToken = default)
    {
        userId = RequireUserId(userId);
        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderForUserAsync(userId, orderId, cancellationToken);

            if (order.Status is OrderStatus.Authorized or OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                return order;
            }
            if (order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException("This order has been cancelled and cannot be paid.", 409, "ORDER_CANCELLED");
            }

            string? vaultId = null;
            int? savedPaymentMethodId = null;
            string? savedCardBrand = null;
            string? savedCardLast4 = null;
            PayPalCardDetails? cardDetails = null;

            if (input.PaymentMethodId.HasValue)
            {
                var saved = await _context.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == input.PaymentMethodId.Value && m.OwnerId == userId, cancellationToken);
                if (saved == null)
                {
                    throw new PaymentOperationException("Saved payment method was not found.", 404, "PAYMENT_METHOD_NOT_FOUND");
                }
                vaultId = saved.PayPalVaultId;
                savedPaymentMethodId = saved.Id;
                savedCardBrand = saved.Brand;
                savedCardLast4 = saved.Last4;
            }
            else if (input.Card != null)
            {
                cardDetails = BuildPayPalCardDetails(input.Card);
            }
            else
            {
                throw new PaymentOperationException("Provide card details or a saved payment method id.", 400, "PAYMENT_SOURCE_REQUIRED");
            }

            var amount = RoundMoney(order.Total());
            if (amount <= 0m)
            {
                throw new PaymentOperationException("Order total must be greater than zero.", 400, "INVALID_ORDER_TOTAL");
            }
            var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;
            order.SetCurrency(currency);

            PayPalAuthorizationResult result;
            try
            {
                result = await _payPal.CreateAuthorizationAsync(
                    vaultId,
                    cardDetails,
                    amount,
                    currency,
                    referenceId: $"order-{order.Id}",
                    invoiceId: BuildInvoiceId(order),
                    customId: BuildCustomId(order.Id),
                    requestId: $"pay-{BuildOrderReference(order)}",
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "PayPal could not authorize the payment");
            }

            order.MarkAuthorized(
                result.PayPalOrderId,
                result.AuthorizationId,
                result.AuthorizationStatus,
                result.ExpiresAt,
                result.Currency ?? currency,
                result.CardBrand ?? savedCardBrand,
                result.CardLast4 ?? savedCardLast4,
                savedPaymentMethodId);

            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);

            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                return order;
            }
            if (order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException("Order is cancelled and cannot be fulfilled.", 409, "ORDER_CANCELLED");
            }
            if (order.Status != OrderStatus.Authorized || string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                throw new PaymentOperationException("Order has not been authorized; pay for the order before fulfilment.", 409, "ORDER_NOT_AUTHORIZED");
            }

            var amount = RoundMoney(order.Total());
            var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;
            order.SetCurrency(currency);

            var reauthorizedDuringThisCall = false;

            if (IsAuthorizationStale(order))
            {
                var reauth = await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
                if (reauth)
                {
                    reauthorizedDuringThisCall = true;
                }
            }

            while (true)
            {
                try
                {
                    var capture = await _payPal.CaptureAuthorizationAsync(
                        order.AuthorizationId!,
                        amount,
                        currency,
                        invoiceId: BuildInvoiceId(order),
                        customId: BuildCustomId(order.Id),
                        requestId: $"capture-{BuildOrderReference(order)}-{order.AuthorizationId}",
                        cancellationToken);

                    if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new PaymentOperationException(
                            $"PayPal did not complete the capture (status: {capture.Status}). The order was not fulfilled; retry fulfilment or review the payment in PayPal.",
                            409,
                            "CAPTURE_NOT_COMPLETED");
                    }

                    var fee = capture.PayPalFee ?? 0m;
                    var net = capture.NetAmount ?? (capture.Amount - fee);
                    order.MarkFulfilled(
                        capture.CaptureId,
                        capture.Status,
                        capture.Amount,
                        fee,
                        net,
                        capture.Currency ?? currency);

                    await _context.SaveChangesAsync(cancellationToken);
                    return order;
                }
                catch (PayPalApiException ex)
                {
                    if (IsExpiredAuthorizationError(ex))
                    {
                        if (reauthorizedDuringThisCall || order.ReauthorizedAt.HasValue)
                        {
                            throw BuildRenewalFailedException(order, ex);
                        }

                        var renewed = await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
                        if (!renewed)
                        {
                            throw BuildRenewalFailedException(order, ex);
                        }

                        reauthorizedDuringThisCall = true;
                        continue;
                    }

                    if (ex.HasIssue("AUTHORIZATION_VOIDED"))
                    {
                        throw new PaymentOperationException(
                            "The PayPal authorization has been voided and cannot be captured. Cancel the order or have the shopper pay again with a new order.",
                            409,
                            "AUTHORIZATION_VOIDED");
                    }

                    if (ex.HasIssue("AUTHORIZATION_ALREADY_CAPTURED"))
                    {
                        throw new PaymentOperationException(
                            "The PayPal authorization has already been captured. Reconcile the capture before retrying fulfilment.",
                            409,
                            "AUTHORIZATION_ALREADY_CAPTURED");
                    }

                    throw MapPayPalException(ex, "PayPal could not capture the payment");
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);

            if (order.Status == OrderStatus.Cancelled)
            {
                return order;
            }
            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                throw new PaymentOperationException(
                    "Order has already been fulfilled and captured; use the refunds endpoint instead of cancel.",
                    409,
                    "ORDER_ALREADY_FULFILLED");
            }

            if (order.Status == OrderStatus.Authorized && !string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                try
                {
                    await _payPal.VoidAuthorizationAsync(
                        order.AuthorizationId!,
                        $"void-{BuildOrderReference(order)}",
                        cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    if (ex.HasIssue("AUTHORIZATION_VOIDED") || ex.HasIssue("AUTHORIZATION_ALREADY_VOIDED"))
                    {
                        // Already released at PayPal; continue and persist the cancelled state.
                    }
                    else if (ex.HasIssue("AUTHORIZATION_ALREADY_CAPTURED"))
                    {
                        throw new PaymentOperationException(
                            "Cannot cancel because the payment has already been captured; use the refunds endpoint instead.",
                            409,
                            "ORDER_ALREADY_FULFILLED");
                    }
                    else if (IsExpiredAuthorizationError(ex))
                    {
                        // An expired authorization no longer holds funds.
                    }
                    else
                    {
                        throw MapPayPalException(ex, "PayPal could not void the authorization");
                    }
                }
            }

            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PaymentRefund> RefundOrderAsync(
        string userId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default)
    {
        userId = RequireUserId(userId);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException("An idempotency key is required for refunds.", 400, "IDEMPOTENCY_KEY_REQUIRED");
        }
        idempotencyKey = idempotencyKey.Trim();

        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderForUserAsync(userId, orderId, cancellationToken);

            var existing = order.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing != null)
            {
                return existing;
            }

            if (order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
                || string.IsNullOrWhiteSpace(order.CaptureId)
                || !order.CapturedAmount.HasValue)
            {
                throw new PaymentOperationException(
                    "Order has not been fulfilled and captured; only captured payments can be refunded. Use cancel before fulfilment to release the hold.",
                    409,
                    "ORDER_NOT_FULFILLED");
            }

            var remaining = RoundMoney(order.RefundableAmount());
            if (remaining <= 0m)
            {
                throw new PaymentOperationException("The captured payment has already been fully refunded.", 409, "CAPTURE_FULLY_REFUNDED");
            }

            decimal refundAmount;
            if (amount.HasValue)
            {
                refundAmount = RoundMoney(amount.Value);
                if (refundAmount <= 0m)
                {
                    throw new PaymentOperationException("Refund amount must be greater than zero.", 400, "INVALID_REFUND_AMOUNT");
                }
                if (refundAmount > remaining)
                {
                    throw new PaymentOperationException(
                        $"Refund amount {refundAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.",
                        400,
                        "REFUND_AMOUNT_EXCEEDED");
                }
            }
            else
            {
                refundAmount = remaining;
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;

            PayPalRefundResult result;
            try
            {
                result = await _payPal.RefundCaptureAsync(
                    order.CaptureId!,
                    refundAmount,
                    currency,
                    requestId: BuildRefundRequestId(order, idempotencyKey),
                    note: note,
                    customId: $"refund-{order.Id}",
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                if (ex.HasIssue("CAPTURE_FULLY_REFUNDED") || ex.HasIssue("CAPTURED_AMOUNT_FULLY_REFUNDED"))
                {
                    throw new PaymentOperationException("The captured payment has already been fully refunded.", 409, "CAPTURE_FULLY_REFUNDED");
                }
                if (ex.HasIssue("REFUND_AMOUNT_EXCEEDED"))
                {
                    throw new PaymentOperationException("The requested refund exceeds the amount available to refund.", 400, "REFUND_AMOUNT_EXCEEDED");
                }
                throw MapPayPalException(ex, "PayPal could not refund the payment");
            }

            var actualAmount = result.Amount > 0m ? RoundMoney(result.Amount) : refundAmount;
            var refund = new PaymentRefund(
                order.Id,
                result.RefundId,
                idempotencyKey,
                actualAmount,
                result.Currency ?? currency,
                result.Status,
                note);
            refund.UpdateFromPayPal(result.Status, result.PayPalFee, result.NetAmount);

            _context.PaymentRefunds.Add(refund);
            order.AddRefund(refund);
            await _context.SaveChangesAsync(cancellationToken);
            return refund;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Order>> GetOrdersForUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        userId = RequireUserId(userId);
        return await _context.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .Include(o => o.Refunds)
            .Where(o => o.BuyerId == userId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<ReconciliationResult> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentOperationException("The 'from' date-time must be earlier than or equal to 'to'.", 400, "INVALID_DATE_RANGE");
        }

        var result = new ReconciliationResult
        {
            From = from,
            To = to
        };

        var transactions = new List<PayPalTransactionRecord>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursor = from.ToUniversalTime();
        var end = to.ToUniversalTime();

        while (cursor <= end)
        {
            var windowEnd = cursor.AddDays(30) < end ? cursor.AddDays(30) : end;
            var page = 1;
            var totalPages = 1;
            var safety = 0;

            while (page <= totalPages && safety < 10000)
            {
                safety++;
                var pageResult = await _payPal.SearchTransactionsAsync(cursor, windowEnd, page, 500, cancellationToken);
                foreach (var tx in pageResult.Transactions)
                {
                    var key = $"{tx.TransactionId}|{tx.TransactionEventCode}|{tx.InitiationDate:O}";
                    if (seen.Add(key))
                    {
                        transactions.Add(tx);
                    }
                }

                if (pageResult.TotalPages > 0)
                {
                    totalPages = pageResult.TotalPages;
                }
                else if (pageResult.TotalItems > 0)
                {
                    totalPages = (int)Math.Ceiling(pageResult.TotalItems / 500d);
                }
                else
                {
                    totalPages = page == 1 ? 1 : totalPages;
                    if (pageResult.Transactions.Count == 0)
                    {
                        break;
                    }
                }

                page++;
            }

            if (windowEnd >= end)
            {
                break;
            }
            cursor = windowEnd.AddSeconds(1);
        }

        result.PayPalTransactions = transactions;

        var allOrders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .Include(o => o.Refunds)
            .ToListAsync(cancellationToken);

        var paidOrders = allOrders
            .Where(HasPayPalState)
            .ToList();

        var activeOrders = paidOrders
            .Where(o => HasActivityInRange(o, from, to))
            .ToList();

        var matchedOrderIds = new HashSet<int>();
        var matchedTransactions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tx in transactions)
        {
            var match = FindMatchingOrder(tx, paidOrders);
            if (match.Order != null)
            {
                matchedOrderIds.Add(match.Order.Id);
                matchedTransactions.Add(tx.TransactionId);
                result.Matched.Add(new ReconciliationMatch
                {
                    OrderId = match.Order.Id,
                    TransactionId = tx.TransactionId,
                    Basis = match.Basis,
                    TransactionAmount = tx.Amount,
                    Currency = tx.Currency,
                    OrderStatus = match.Order.Status.ToString()
                });
            }
            else
            {
                result.OnlyInPayPal.Add(tx);
            }
        }

        result.EshopOrders = activeOrders
            .Concat(paidOrders.Where(o => matchedOrderIds.Contains(o.Id)))
            .GroupBy(o => o.Id)
            .Select(g => g.First())
            .OrderBy(o => o.Id)
            .ToList();

        result.OnlyInEshop = activeOrders
            .Where(o => !matchedOrderIds.Contains(o.Id))
            .OrderBy(o => o.Id)
            .ToList();

        return result;
    }

    public async Task<SavedPaymentMethod> SavePaymentMethodAsync(string userId, CardDetailsInput card, CancellationToken cancellationToken = default)
    {
        userId = RequireUserId(userId);
        var cardDetails = BuildPayPalCardDetails(card);

        var customerId = await _context.SavedPaymentMethods
            .AsNoTracking()
            .Where(m => m.OwnerId == userId && m.PayPalCustomerId != null)
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => m.PayPalCustomerId)
            .FirstOrDefaultAsync(cancellationToken);

        PayPalSavedCardResult result;
        try
        {
            result = await _payPal.SaveCardAsync(
                cardDetails,
                customerId,
                $"savecard-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "PayPal could not save the card");
        }

        var saved = new SavedPaymentMethod(
            userId,
            result.VaultId,
            result.CustomerId ?? customerId,
            result.Brand,
            result.Last4,
            result.Expiry,
            result.CardholderName);

        _context.SavedPaymentMethods.Add(saved);
        await _context.SaveChangesAsync(cancellationToken);
        return saved;
    }

    public async Task<IReadOnlyList<SavedPaymentMethod>> GetPaymentMethodsAsync(string userId, CancellationToken cancellationToken = default)
    {
        userId = RequireUserId(userId);
        return await _context.SavedPaymentMethods
            .AsNoTracking()
            .Where(m => m.OwnerId == userId)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(string userId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        userId = RequireUserId(userId);
        var method = await _context.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == userId, cancellationToken);
        if (method == null)
        {
            throw new PaymentOperationException("Saved payment method was not found.", 404, "PAYMENT_METHOD_NOT_FOUND");
        }

        try
        {
            await _payPal.DeletePaymentTokenAsync(method.PayPalVaultId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            if (ex.StatusCode != 404)
            {
                _logger.LogWarning(ex, "PayPal payment token deletion failed for saved payment method {PaymentMethodId}; removing local reference.", method.Id);
            }
        }

        _context.SavedPaymentMethods.Remove(method);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<Order> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await _context.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException("Order was not found.", 404, "ORDER_NOT_FOUND");
        }
        return order;
    }

    private async Task<Order> LoadOrderForUserAsync(string userId, int orderId, CancellationToken cancellationToken)
    {
        var order = await _context.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == userId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException("Order was not found.", 404, "ORDER_NOT_FOUND");
        }
        return order;
    }

    private static bool IsAuthorizationStale(Order order)
    {
        var now = DateTimeOffset.UtcNow;
        if (order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= now)
        {
            return true;
        }

        if (!order.ReauthorizedAt.HasValue
            && order.AuthorizedAt.HasValue
            && now - order.AuthorizedAt.Value > TimeSpan.FromDays(3))
        {
            return true;
        }

        return false;
    }

    private async Task<bool> RenewAuthorizationAsync(Order order, decimal amount, string currency, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            return false;
        }

        try
        {
            var result = await _payPal.ReauthorizeAsync(
                order.AuthorizationId!,
                amount,
                currency,
                $"reauth-{BuildOrderReference(order)}",
                cancellationToken);

            order.UpdateAuthorizationAfterReauthorize(
                result.AuthorizationId,
                result.AuthorizationStatus,
                result.ExpiresAt);

            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (PayPalApiException ex)
        {
            if (ex.HasIssue("REAUTHORIZATION_TOO_SOON"))
            {
                return false;
            }
            throw BuildRenewalFailedException(order, ex);
        }
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex) =>
        ex.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase))
        || ex.Message.Contains("expired", StringComparison.OrdinalIgnoreCase);

    private static PaymentOperationException BuildRenewalFailedException(Order order, PayPalApiException ex)
    {
        var reason = string.IsNullOrWhiteSpace(ex.Message) ? "PayPal rejected the renewal." : ex.Message;
        return new PaymentOperationException(
            $"Authorization {order.AuthorizationId} has expired and could not be renewed: {reason} " +
            "The order cannot be fulfilled with this authorization. Cancel the order or have the shopper pay again with a new order.",
            409,
            "AUTHORIZATION_RENEWAL_FAILED");
    }

    private static PaymentOperationException MapPayPalException(PayPalApiException ex, string context)
    {
        if (ex.HasIssue("PAYER_ACTION_REQUIRED"))
        {
            return new PaymentOperationException(
                $"{context}: PayPal requires shopper approval in a browser (3D Secure/payer action).",
                422,
                "PAYER_ACTION_REQUIRED");
        }

        var status = ex.StatusCode is 400 or 422 ? 422 : 502;
        var code = string.IsNullOrWhiteSpace(ex.Name) ? "PAYPAL_ERROR" : ex.Name;
        return new PaymentOperationException($"{context}: {ex.Message}", status, code);
    }

    private static PayPalCardDetails BuildPayPalCardDetails(CardDetailsInput? input)
    {
        if (input == null)
        {
            throw new PaymentOperationException("Card details are required.", 400, "CARD_DETAILS_REQUIRED");
        }

        var number = (input.Number ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty).Trim();
        if (!Regex.IsMatch(number, @"^[0-9]{13,19}$"))
        {
            throw new PaymentOperationException("A valid card number is required.", 400, "INVALID_CARD_NUMBER");
        }

        var expiry = NormalizeExpiry(input.Expiry);
        if (expiry == null)
        {
            throw new PaymentOperationException("A valid card expiry date is required (use YYYY-MM).", 400, "INVALID_CARD_EXPIRY");
        }

        var securityCode = input.SecurityCode?.Trim();
        if (!string.IsNullOrEmpty(securityCode) && !Regex.IsMatch(securityCode, @"^[0-9]{3,4}$"))
        {
            throw new PaymentOperationException("A valid card security code is required.", 400, "INVALID_SECURITY_CODE");
        }

        var name = string.IsNullOrWhiteSpace(input.Name) ? "Cardholder" : input.Name!.Trim();
        var address = input.BillingAddress;
        return new PayPalCardDetails
        {
            Number = number,
            Expiry = expiry!,
            SecurityCode = string.IsNullOrEmpty(securityCode) ? null : securityCode,
            Name = name,
            BillingAddress = new PayPalBillingAddress
            {
                AddressLine1 = string.IsNullOrWhiteSpace(address?.AddressLine1) ? "2211 N First Street" : address!.AddressLine1,
                AddressLine2 = address?.AddressLine2,
                AdminArea1 = string.IsNullOrWhiteSpace(address?.State) ? "CA" : address!.State,
                AdminArea2 = string.IsNullOrWhiteSpace(address?.City) ? "San Jose" : address!.City,
                PostalCode = string.IsNullOrWhiteSpace(address?.PostalCode) ? "95131" : address!.PostalCode,
                CountryCode = string.IsNullOrWhiteSpace(address?.Country) ? "US" : address!.Country
            }
        };
    }

    private static string? NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            return null;
        }

        var value = expiry.Trim();
        if (value.Length == 6 && value.All(char.IsDigit))
        {
            value = value[..4] + "-" + value[4..];
        }

        var parts = value.Split(new[] { '/', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        int month;
        int year;
        if (parts[0].Length == 4)
        {
            if (!int.TryParse(parts[0], out year) || !int.TryParse(parts[1], out month)) return null;
        }
        else if (parts[1].Length == 4)
        {
            if (!int.TryParse(parts[0], out month) || !int.TryParse(parts[1], out year)) return null;
        }
        else if (parts[1].Length == 2)
        {
            if (!int.TryParse(parts[0], out month) || !int.TryParse(parts[1], out var shortYear)) return null;
            year = 2000 + shortYear;
        }
        else
        {
            return null;
        }

        if (month < 1 || month > 12 || year < 2000 || year > 2100)
        {
            return null;
        }

        return $"{year:D4}-{month:D2}";
    }

    private static decimal RoundMoney(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string BuildOrderReference(Order order) => $"{order.Id}-{order.OrderDate.ToUnixTimeMilliseconds()}";

    private static string BuildInvoiceId(Order order) => $"order-{BuildOrderReference(order)}";

    private static string BuildCustomId(int orderId) => $"eshop-order-{orderId}";

    private static string BuildRefundRequestId(Order order, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey));
        var hex = Convert.ToHexString(hash).ToLowerInvariant()[..24];
        return $"refund-{BuildOrderReference(order)}-{hex}";
    }

    private static bool HasPayPalState(Order order) =>
        !string.IsNullOrWhiteSpace(order.PayPalOrderId)
        || !string.IsNullOrWhiteSpace(order.AuthorizationId)
        || !string.IsNullOrWhiteSpace(order.CaptureId)
        || order.Refunds.Count > 0;

    private static bool HasActivityInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        bool InRange(DateTimeOffset? value) => value.HasValue && value.Value >= from && value.Value <= to;

        if (InRange(order.AuthorizedAt) || InRange(order.FulfilledAt) || InRange(order.CancelledAt))
        {
            return true;
        }

        if (order.Refunds.Any(r => InRange(r.CreatedAt)))
        {
            return true;
        }

        if (!order.AuthorizedAt.HasValue && !order.FulfilledAt.HasValue && !order.CancelledAt.HasValue && order.Refunds.Count == 0)
        {
            return InRange(order.OrderDate);
        }

        return false;
    }

    private static (Order? Order, string Basis) FindMatchingOrder(PayPalTransactionRecord tx, List<Order> paidOrders)
    {
        foreach (var order in paidOrders)
        {
            var identifiers = new List<(string Value, string Basis)>();
            if (!string.IsNullOrWhiteSpace(order.PayPalOrderId)) identifiers.Add((order.PayPalOrderId!, "paypalOrderId"));
            if (!string.IsNullOrWhiteSpace(order.AuthorizationId)) identifiers.Add((order.AuthorizationId!, "authorizationId"));
            if (!string.IsNullOrWhiteSpace(order.CaptureId)) identifiers.Add((order.CaptureId!, "captureId"));
            foreach (var refund in order.Refunds)
            {
                if (!string.IsNullOrWhiteSpace(refund.PayPalRefundId)) identifiers.Add((refund.PayPalRefundId, "refundId"));
            }
            identifiers.Add((BuildInvoiceId(order), "invoiceId"));
            identifiers.Add((BuildCustomId(order.Id), "customId"));

            foreach (var identifier in identifiers)
            {
                if (string.Equals(tx.TransactionId, identifier.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return (order, identifier.Basis);
                }
                if (string.Equals(tx.PayPalReferenceId, identifier.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return (order, identifier.Basis);
                }
                if (string.Equals(tx.InvoiceId, identifier.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return (order, identifier.Basis);
                }
                if (string.Equals(tx.CustomField, identifier.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return (order, identifier.Basis);
                }
            }
        }

        var invoiceOrderId = TryExtractOrderId(tx.InvoiceId);
        if (invoiceOrderId.HasValue)
        {
            var order = paidOrders.FirstOrDefault(o => o.Id == invoiceOrderId.Value);
            if (order != null) return (order, "invoiceId");
        }

        var customOrderId = TryExtractOrderId(tx.CustomField);
        if (customOrderId.HasValue)
        {
            var order = paidOrders.FirstOrDefault(o => o.Id == customOrderId.Value);
            if (order != null) return (order, "customId");
        }

        return (null, string.Empty);
    }

    private static int? TryExtractOrderId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = Regex.Match(value, @"(?:order-|eshop-order-)(\d+)", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var orderId))
        {
            return orderId;
        }

        return int.TryParse(value.Trim(), out var plainId) ? plainId : null;
    }
}
