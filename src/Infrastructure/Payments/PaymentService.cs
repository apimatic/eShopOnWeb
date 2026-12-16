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
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _db;
    private readonly IPayPalClient _paypal;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext db,
        IPayPalClient paypal,
        IOptions<PayPalOptions> options,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<OrderDetails> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderLine> items,
        PaymentAddress? shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException("A signed-in shopper is required.", 401);
        }
        if (items == null || items.Count == 0)
        {
            throw new PaymentOperationException("At least one catalog item is required.", 400);
        }
        if (items.Any(i => i.CatalogItemId <= 0 || i.Quantity <= 0))
        {
            throw new PaymentOperationException("Each item must have a positive catalogItemId and quantity.", 400);
        }

        var currency = GetCurrency();
        var catalogIds = items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalogItems = await _db.CatalogItems
            .AsNoTracking()
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var catalogById = catalogItems.ToDictionary(c => c.Id);

        var orderItems = new List<OrderItem>();
        foreach (var line in items)
        {
            if (!catalogById.TryGetValue(line.CatalogItemId, out var catalogItem))
            {
                throw new PaymentOperationException($"Catalog item {line.CatalogItemId} was not found.", 400);
            }

            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, catalogItem.PictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var address = ToShippingAddress(shippingAddress);
        var order = new Order(buyerId, address, orderItems, currency);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        return new OrderDetails(order, Array.Empty<PaymentRefund>());
    }

    public async Task<OrderDetails> PayOrderAsync(
        string buyerId,
        int orderId,
        PaymentCardDetails? card,
        int? savedPaymentMethodId,
        CancellationToken cancellationToken = default)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await GetTrackedOrderAsync(orderId, cancellationToken);
        if (order == null || !IsOwner(order, buyerId))
        {
            throw new PaymentOperationException("Order was not found.", 404);
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentOperationException("A cancelled order cannot be paid.", 409, "ORDER_CANCELLED");
        }

        if (order.Status != OrderStatus.AwaitingPayment ||
            order.PaymentStatus is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            // Idempotent effect: never authorize the same order twice.
            return await BuildOrderDetailsAsync(order, cancellationToken);
        }

        var hasCard = HasCardDetails(card);
        if (savedPaymentMethodId.HasValue && hasCard)
        {
            throw new PaymentOperationException("Provide either card details or a saved paymentMethodId, not both.", 400);
        }
        if (!savedPaymentMethodId.HasValue && !hasCard)
        {
            throw new PaymentOperationException("Provide card details or a saved paymentMethodId.", 400);
        }

        string? vaultId = null;
        int? paymentMethodId = null;
        PayPalBillingAddress? billingAddress = null;
        string? cardNumber = null;
        string? cardExpiry = null;
        string? cardSecurityCode = null;
        string? cardholderName = null;

        if (savedPaymentMethodId.HasValue)
        {
            var savedCard = await _db.PaymentMethods
                .FirstOrDefaultAsync(pm => pm.Id == savedPaymentMethodId.Value, cancellationToken);
            if (savedCard == null || !string.Equals(savedCard.OwnerId, buyerId, StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException("Saved payment method was not found.", 404);
            }
            if (string.IsNullOrWhiteSpace(savedCard.CardId))
            {
                throw new PaymentOperationException("Saved payment method has no usable PayPal token.", 409);
            }

            vaultId = savedCard.CardId;
            paymentMethodId = savedCard.Id;
        }
        else
        {
            var normalized = NormalizeCard(card!, ToBillingAddress(order.ShipToAddress));
            cardNumber = normalized.Number;
            cardExpiry = normalized.Expiry;
            cardSecurityCode = normalized.SecurityCode;
            cardholderName = normalized.CardholderName;
            billingAddress = normalized.BillingAddress;
        }

        if (order.PaymentStatus != PaymentStatus.Processing || order.PaymentAttempt <= 0)
        {
            order.BeginPaymentAttempt();
            await _db.SaveChangesAsync(cancellationToken);
        }

        var attempt = order.PaymentAttempt;
        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency;
        var request = new PayPalCreateOrderRequest
        {
            Amount = order.Total(),
            Currency = currency,
            CustomId = order.PaymentReference,
            InvoiceId = $"{order.PaymentReference}-{attempt}",
            Description = $"eShopOnWeb order {order.Id}",
            VaultId = vaultId,
            CardNumber = cardNumber,
            CardExpiry = cardExpiry,
            CardSecurityCode = cardSecurityCode,
            CardholderName = cardholderName,
            BillingAddress = billingAddress
        };

        PayPalOrderResult result;
        try
        {
            result = await _paypal.CreateOrderAsync(
                request,
                $"eshop-pay-{order.Id}-{order.OrderDate.UtcTicks}-{attempt}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsPayerActionRequired(ex))
        {
            order.MarkPaymentFailed();
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(
                "PayPal requires shopper approval in a browser (PAYER_ACTION_REQUIRED). This integration does not support a browser approval round-trip.",
                422,
                "PAYER_ACTION_REQUIRED");
        }
        catch (PayPalApiException)
        {
            order.MarkPaymentFailed();
            await _db.SaveChangesAsync(cancellationToken);
            throw;
        }

        if (result.PayerActionRequired)
        {
            order.MarkPaymentFailed();
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(
                "PayPal requires shopper approval in a browser (PAYER_ACTION_REQUIRED). This integration does not support a browser approval round-trip.",
                422,
                "PAYER_ACTION_REQUIRED");
        }

        var authorization = result.Authorizations.FirstOrDefault();
        if (authorization == null && !string.IsNullOrWhiteSpace(result.OrderId))
        {
            try
            {
                var orderDetails = await _paypal.GetOrderAsync(result.OrderId, cancellationToken);
                result = orderDetails;
                authorization = result.Authorizations.FirstOrDefault();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to fetch PayPal order {PayPalOrderId} after authorization.", result.OrderId);
            }
        }

        if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            order.MarkPaymentFailed();
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException("PayPal did not return an authorization for the order.", 502, "AUTHORIZATION_MISSING");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            order.MarkPaymentFailed();
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException("PayPal denied the card authorization.", 422, "AUTHORIZATION_DENIED");
        }
        if (string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            order.MarkPaymentFailed();
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException("PayPal voided the card authorization.", 422, "AUTHORIZATION_VOIDED");
        }

        order.MarkAuthorized(
            result.OrderId,
            authorization.Id,
            authorization.Status,
            authorization.ExpiresAt,
            paymentMethodId);
        await _db.SaveChangesAsync(cancellationToken);
        return await BuildOrderDetailsAsync(order, cancellationToken);
    }

    public async Task<OrderDetails> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await GetTrackedOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException("Order was not found.", 404);
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentOperationException("A cancelled order cannot be fulfilled.", 409, "ORDER_CANCELLED");
        }
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
        {
            // Idempotent effect: never capture the same authorization twice.
            return await BuildOrderDetailsAsync(order, cancellationToken);
        }
        if (order.Status == OrderStatus.AwaitingPayment || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentOperationException("Order has not been authorized. The shopper must pay before fulfilment.", 409, "NOT_AUTHORIZED");
        }

        var authorizationId = order.AuthorizationId!;
        var amount = order.Total();
        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency;
        var invoiceId = $"{order.PaymentReference}-CAPTURE";

        if (order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow)
        {
            authorizationId = await RenewAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
        }

        PayPalCaptureResult capture;
        try
        {
            capture = await _paypal.CaptureAuthorizationAsync(
                authorizationId,
                amount,
                currency,
                $"eshop-capture-{order.Id}-{authorizationId}",
                invoiceId,
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsAuthorizationExpired(ex))
        {
            authorizationId = await RenewAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
            try
            {
                capture = await _paypal.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    currency,
                    $"eshop-capture-{order.Id}-{authorizationId}",
                    invoiceId,
                    cancellationToken);
            }
            catch (PayPalApiException retryEx)
            {
                if (await HandleCaptureFailureAsync(order, authorizationId, retryEx, cancellationToken))
                {
                    return await BuildOrderDetailsAsync(order, cancellationToken);
                }
                throw;
            }
        }
        catch (PayPalApiException ex)
        {
            if (await HandleCaptureFailureAsync(order, authorizationId, ex, cancellationToken))
            {
                return await BuildOrderDetailsAsync(order, cancellationToken);
            }
            throw;
        }

        await ApplyCaptureAsync(order, capture, cancellationToken);
        return await BuildOrderDetailsAsync(order, cancellationToken);
    }

    public async Task<OrderDetails> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await GetTrackedOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException("Order was not found.", 404);
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return await BuildOrderDetailsAsync(order, cancellationToken);
        }
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded ||
            !string.IsNullOrWhiteSpace(order.CaptureId))
        {
            throw new PaymentOperationException(
                "Cannot cancel an order that has already been fulfilled/captured. Use the refunds endpoint to return funds.",
                409,
                "ALREADY_FULFILLED");
        }

        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            order.MarkCancelled(false);
            await _db.SaveChangesAsync(cancellationToken);
            return await BuildOrderDetailsAsync(order, cancellationToken);
        }

        if (order.PaymentStatus == PaymentStatus.Voided ||
            string.Equals(order.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            order.MarkCancelled(true);
            await _db.SaveChangesAsync(cancellationToken);
            return await BuildOrderDetailsAsync(order, cancellationToken);
        }

        var authorizationId = order.AuthorizationId!;
        try
        {
            await _paypal.VoidAuthorizationAsync(
                authorizationId,
                $"eshop-void-{order.Id}-{authorizationId}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.HasIssue("AUTHORIZATION_VOIDED") || ex.HasIssue("PREVIOUSLY_VOIDED"))
        {
            // Already released on PayPal's side; fall through and record the cancellation.
        }
        catch (PayPalApiException ex) when (ex.HasIssue("PREVIOUSLY_CAPTURED") || ex.HasIssue("AUTHORIZATION_ALREADY_CAPTURED"))
        {
            throw new PaymentOperationException(
                "Cannot cancel: the authorization has already been captured. Use the refunds flow to return funds.",
                409,
                ex.PrimaryIssue ?? "ALREADY_CAPTURED");
        }

        order.MarkCancelled(true);
        await _db.SaveChangesAsync(cancellationToken);
        return await BuildOrderDetailsAsync(order, cancellationToken);
    }

    public async Task<RefundResult> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException("An idempotency key is required for refunds.", 400, "IDEMPOTENCY_KEY_REQUIRED");
        }
        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 10000)
        {
            throw new PaymentOperationException("The idempotency key is too long.", 400);
        }

        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await GetTrackedOrderAsync(orderId, cancellationToken);
        if (order == null || !IsOwner(order, buyerId))
        {
            throw new PaymentOperationException("Order was not found.", 404);
        }

        var refunds = await _db.PaymentRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var existing = refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing != null)
        {
            if (amount.HasValue && decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero) != existing.Amount)
            {
                throw new PaymentOperationException(
                    "This idempotency key was already used for a refund with a different amount.",
                    409,
                    "IDEMPOTENCY_KEY_CONFLICT");
            }
            var capturedForReplay = order.CapturedAmount ?? 0m;
            var totalForReplay = decimal.Round(refunds.Sum(r => r.Amount), 2);
            var remainingForReplay = Math.Max(0m, decimal.Round(capturedForReplay - totalForReplay, 2));
            return new RefundResult(existing, order, totalForReplay, remainingForReplay, true);
        }

        if (order.CaptureId == null ||
            order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded))
        {
            throw new PaymentOperationException(
                "Only a fulfilled/captured order can be refunded.",
                409,
                "NOT_FULFILLED");
        }

        var capturedAmount = order.CapturedAmount;
        if (!capturedAmount.HasValue)
        {
            throw new PaymentOperationException("The captured amount is not available for refund.", 409, "CAPTURE_AMOUNT_MISSING");
        }

        var refundedTotal = decimal.Round(refunds.Sum(r => r.Amount), 2);
        var remaining = Math.Max(0m, decimal.Round(capturedAmount.Value - refundedTotal, 2));
        if (remaining <= 0m)
        {
            throw new PaymentOperationException("The captured payment has already been fully refunded.", 409, "ALREADY_REFUNDED");
        }

        decimal requested;
        if (amount.HasValue)
        {
            requested = decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero);
            if (requested <= 0m)
            {
                throw new PaymentOperationException("Refund amount must be greater than zero.", 400, "INVALID_REFUND_AMOUNT");
            }
            if (requested > remaining)
            {
                throw new PaymentOperationException(
                    $"Refund amount {requested.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.",
                    400,
                    "REFUND_AMOUNT_EXCEEDED");
            }
        }
        else
        {
            requested = remaining;
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency;
        var invoiceId = $"{order.PaymentReference}-R-{ShortHash(idempotencyKey)}";
        var customId = order.PaymentReference;
        var payPalRequestId = $"eshop-refund-{order.Id}-{order.CaptureId}-{ShortHash(idempotencyKey)}";

        PayPalRefundResult paypalRefund;
        try
        {
            paypalRefund = await _paypal.RefundCaptureAsync(
                order.CaptureId!,
                requested,
                currency,
                payPalRequestId,
                invoiceId,
                customId,
                reason,
                cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.HasIssue("REFUND_AMOUNT_EXCEEDED"))
        {
            throw new PaymentOperationException(
                "PayPal rejected the refund because it exceeds the remaining refundable amount on the capture.",
                400,
                ex.PrimaryIssue ?? "REFUND_AMOUNT_EXCEEDED");
        }

        if (string.IsNullOrWhiteSpace(paypalRefund.Id))
        {
            throw new PaymentOperationException("PayPal did not return a refund ID.", 502, "REFUND_ID_MISSING");
        }
        if (string.Equals(paypalRefund.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paypalRefund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                $"PayPal refund {paypalRefund.Id} returned status {paypalRefund.Status}.",
                422,
                "REFUND_FAILED");
        }

        var refundAmount = paypalRefund.Amount ?? requested;
        var refundCurrency = paypalRefund.Currency ?? currency;
        var refund = new PaymentRefund(
            order.Id,
            refundCurrency,
            refundAmount,
            idempotencyKey,
            reason,
            paypalRefund.Id,
            paypalRefund.Status,
            paypalRefund.PayPalFee,
            paypalRefund.NetAmount,
            paypalRefund.TotalRefundedAmount);

        _db.PaymentRefunds.Add(refund);
        var newTotalRefunded = decimal.Round(refundedTotal + refundAmount, 2);
        order.MarkRefunded(newTotalRefunded, capturedAmount.Value);
        await _db.SaveChangesAsync(cancellationToken);

        var remainingAfter = Math.Max(0m, decimal.Round(capturedAmount.Value - newTotalRefunded, 2));
        return new RefundResult(refund, order, newTotalRefunded, remainingAfter, false);
    }

    public async Task<IReadOnlyList<OrderDetails>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = orderIds.Count == 0
            ? new List<PaymentRefund>()
            : await _db.PaymentRefunds
                .AsNoTracking()
                .Where(r => orderIds.Contains(r.OrderId))
                .OrderBy(r => r.Id)
                .ToListAsync(cancellationToken);

        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => (IReadOnlyList<PaymentRefund>)g.ToList());
        return orders
            .Select(o => new OrderDetails(o, refundsByOrder.TryGetValue(o.Id, out var list) ? list : Array.Empty<PaymentRefund>()))
            .ToList();
    }

    public async Task<ReconciliationReport> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (to < from)
        {
            throw new PaymentOperationException("The 'to' date must be greater than or equal to the 'from' date.", 400);
        }

        var paypalTransactions = await _paypal.GetTransactionsAsync(from, to, cancellationToken);

        var ordersInRange = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.OrderDate >= from && o.OrderDate <= to)
            .OrderBy(o => o.OrderDate)
            .ThenBy(o => o.Id)
            .ToListAsync(cancellationToken);

        var candidateReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var transaction in paypalTransactions)
        {
            foreach (var text in new[] { transaction.CustomId, transaction.InvoiceId })
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }
                var referenceMatch = Regex.Match(text, @"ESHOP-ORDER-[0-9a-fA-F]{32}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (referenceMatch.Success)
                {
                    candidateReferences.Add(referenceMatch.Value);
                }
            }
        }

        var knownReferences = ordersInRange
            .Select(o => o.PaymentReference)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extraReferences = candidateReferences.Where(r => !knownReferences.Contains(r)).ToList();
        var extraOrders = extraReferences.Count == 0
            ? new List<Order>()
            : await _db.Orders
                .AsNoTracking()
                .Include(o => o.OrderItems)
                    .ThenInclude(i => i.ItemOrdered)
                .Where(o => extraReferences.Contains(o.PaymentReference))
                .ToListAsync(cancellationToken);

        var allOrders = ordersInRange.Concat(extraOrders).ToList();
        var allOrderIds = allOrders.Select(o => o.Id).ToList();
        var allRefunds = allOrderIds.Count == 0
            ? new List<PaymentRefund>()
            : await _db.PaymentRefunds
                .AsNoTracking()
                .Where(r => allOrderIds.Contains(r.OrderId))
                .ToListAsync(cancellationToken);
        var refundsByOrder = allRefunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var ordersById = allOrders.ToDictionary(o => o.Id);
        var paymentReferenceToOrderId = allOrders
            .Where(o => !string.IsNullOrWhiteSpace(o.PaymentReference))
            .GroupBy(o => o.PaymentReference, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var paypalIdToOrderId = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var order in allOrders)
        {
            if (!string.IsNullOrWhiteSpace(order.PayPalOrderId)) paypalIdToOrderId[order.PayPalOrderId!] = order.Id;
            if (!string.IsNullOrWhiteSpace(order.AuthorizationId)) paypalIdToOrderId[order.AuthorizationId!] = order.Id;
            if (!string.IsNullOrWhiteSpace(order.CaptureId)) paypalIdToOrderId[order.CaptureId!] = order.Id;
            if (refundsByOrder.TryGetValue(order.Id, out var orderRefunds))
            {
                foreach (var refund in orderRefunds)
                {
                    if (!string.IsNullOrWhiteSpace(refund.PayPalRefundId)) paypalIdToOrderId[refund.PayPalRefundId] = order.Id;
                }
            }
        }

        var orderReportById = allOrders.ToDictionary(
            o => o.Id,
            o => new ReconciliationOrder
            {
                OrderId = o.Id,
                BuyerId = o.BuyerId,
                OrderDate = o.OrderDate,
                OrderStatus = o.Status.ToString(),
                PaymentStatus = o.PaymentStatus.ToString(),
                Total = o.Total(),
                Currency = o.Currency,
                PayPalOrderId = o.PayPalOrderId,
                AuthorizationId = o.AuthorizationId,
                CaptureId = o.CaptureId,
                CapturedAmount = o.CapturedAmount,
                RefundedAmount = o.RefundedAmount
            });

        var report = new ReconciliationReport
        {
            From = from,
            To = to,
            GeneratedAt = DateTimeOffset.UtcNow
        };

        foreach (var transaction in paypalTransactions)
        {
            int? matchedOrderId = null;
            if (!string.IsNullOrWhiteSpace(transaction.TransactionId) &&
                paypalIdToOrderId.TryGetValue(transaction.TransactionId, out var directId))
            {
                matchedOrderId = directId;
            }
            else if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) &&
                     paypalIdToOrderId.TryGetValue(transaction.PayPalReferenceId!, out var referenceId))
            {
                matchedOrderId = referenceId;
            }
            else if (TryMatchPaymentReference(transaction.CustomId, paymentReferenceToOrderId, out var customReferenceId))
            {
                matchedOrderId = customReferenceId;
            }
            else if (TryMatchPaymentReference(transaction.InvoiceId, paymentReferenceToOrderId, out var invoiceReferenceId))
            {
                matchedOrderId = invoiceReferenceId;
            }
            else if (TryExtractOrderId(transaction.CustomId, out var customId) &&
                     ordersById.TryGetValue(customId, out var customOrder) &&
                     IsTransactionAfterOrder(transaction, customOrder))
            {
                matchedOrderId = customId;
            }
            else if (TryExtractOrderId(transaction.InvoiceId, out var invoiceId) &&
                     ordersById.TryGetValue(invoiceId, out var invoiceOrder) &&
                     IsTransactionAfterOrder(transaction, invoiceOrder))
            {
                matchedOrderId = invoiceId;
            }

            var txReport = new ReconciliationTransaction
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                ReferenceIdType = transaction.ReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                FeeAmount = transaction.FeeAmount,
                FeeCurrency = transaction.FeeCurrency,
                CustomId = transaction.CustomId,
                InvoiceId = transaction.InvoiceId,
                InitiationDate = transaction.InitiationDate,
                MatchedOrderId = matchedOrderId
            };

            report.PayPalTransactions.Add(txReport);
            if (matchedOrderId.HasValue)
            {
                orderReportById[matchedOrderId.Value].MatchedTransactionIds.Add(transaction.TransactionId);
            }
            else
            {
                report.UnmatchedPayPalTransactions.Add(txReport);
            }
        }

        report.EshopOrders = ordersInRange.Select(o => orderReportById[o.Id]).ToList();
        report.Matched = report.EshopOrders
            .Where(o => o.MatchedTransactionIds.Count > 0)
            .Select(o => new ReconciliationMatch
            {
                OrderId = o.OrderId,
                TransactionIds = o.MatchedTransactionIds.ToList()
            })
            .ToList();
        report.UnmatchedOrders = report.EshopOrders
            .Where(o => o.MatchedTransactionIds.Count == 0)
            .ToList();

        report.Summary = new ReconciliationSummary
        {
            PayPalTransactionCount = report.PayPalTransactions.Count,
            EshopOrderCount = report.EshopOrders.Count,
            MatchedOrderCount = report.Matched.Count,
            UnmatchedPayPalTransactionCount = report.UnmatchedPayPalTransactions.Count,
            UnmatchedOrderCount = report.UnmatchedOrders.Count
        };

        return report;
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string buyerId,
        PaymentCardDetails card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException("A signed-in shopper is required.", 401);
        }
        if (!HasCardDetails(card))
        {
            throw new PaymentOperationException("Card details are required.", 400);
        }

        var normalized = NormalizeCard(card, null);
        var request = new PayPalCreatePaymentTokenRequest
        {
            MerchantCustomerId = ToMerchantCustomerId(buyerId),
            CardNumber = normalized.Number,
            CardExpiry = normalized.Expiry,
            CardSecurityCode = normalized.SecurityCode,
            CardholderName = normalized.CardholderName,
            BillingAddress = normalized.BillingAddress
        };

        var token = await _paypal.CreatePaymentTokenAsync(request, Guid.NewGuid().ToString("N"), cancellationToken);
        var last4 = token.Last4 ?? normalized.Number[^4..];
        var brand = token.Brand;
        var alias = string.IsNullOrWhiteSpace(brand)
            ? $"Card ending in {last4}"
            : $"{brand} ending in {last4}";

        var paymentMethod = new PaymentMethod(
            buyerId,
            token.Id,
            alias,
            last4,
            brand,
            token.Expiry ?? normalized.Expiry,
            token.CardholderName ?? normalized.CardholderName);

        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        return await _db.PaymentMethods
            .AsNoTracking()
            .Where(pm => pm.OwnerId == buyerId)
            .OrderByDescending(pm => pm.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        var paymentMethod = await _db.PaymentMethods
            .FirstOrDefaultAsync(pm => pm.Id == paymentMethodId, cancellationToken);
        if (paymentMethod == null || !string.Equals(paymentMethod.OwnerId, buyerId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            await _paypal.DeletePaymentTokenAsync(paymentMethod.CardId!, cancellationToken);
        }

        _db.PaymentMethods.Remove(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<string> RenewAuthorizationAsync(
        Order order,
        string oldAuthorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAuthorizationAsync(
                oldAuthorizationId,
                amount,
                currency,
                $"eshop-reauth-{order.Id}-{oldAuthorizationId}",
                cancellationToken);

            if (string.IsNullOrWhiteSpace(renewed.Id))
            {
                throw new PaymentOperationException("PayPal did not return a renewed authorization ID.", 502, "REAUTHORIZATION_ID_MISSING");
            }

            order.MarkAuthorizationRenewed(renewed.Id, renewed.Status, renewed.ExpiresAt);
            await _db.SaveChangesAsync(cancellationToken);
            return renewed.Id;
        }
        catch (PayPalApiException ex)
        {
            order.MarkAuthorizationStatus("EXPIRED");
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(
                $"Authorization {oldAuthorizationId} has gone stale and could not be renewed ({ex.ToActionableMessage()}). " +
                "The order was not fulfilled and no money was captured. The shopper must authorize payment again before an operator can fulfil this order.",
                409,
                ex.PrimaryIssue ?? "AUTHORIZATION_RENEWAL_FAILED");
        }
    }

    private async Task<bool> HandleCaptureFailureAsync(Order order, string authorizationId, PayPalApiException ex, CancellationToken cancellationToken)
    {
        if (ex.HasIssue("AUTHORIZATION_ALREADY_CAPTURED") || ex.HasIssue("PREVIOUSLY_CAPTURED"))
        {
            if (!string.IsNullOrWhiteSpace(order.PayPalOrderId))
            {
                try
                {
                    var paypalOrder = await _paypal.GetOrderAsync(order.PayPalOrderId!, cancellationToken);
                    var existingCapture = paypalOrder.Captures.LastOrDefault();
                    if (existingCapture != null && !string.IsNullOrWhiteSpace(existingCapture.Id))
                    {
                        await ApplyCaptureAsync(order, existingCapture, cancellationToken);
                        return true;
                    }
                }
                catch (Exception recoveryEx)
                {
                    _logger.LogWarning(recoveryEx, "Unable to recover existing capture for order {OrderId}.", order.Id);
                }
            }
            throw new PaymentOperationException(
                $"Authorization {authorizationId} has already been captured. No new capture was made.",
                409,
                ex.PrimaryIssue ?? "AUTHORIZATION_ALREADY_CAPTURED");
        }

        if (ex.HasIssue("AUTHORIZATION_VOIDED") || ex.HasIssue("AUTHORIZATION_DENIED"))
        {
            var status = ex.HasIssue("AUTHORIZATION_VOIDED") ? "VOIDED" : "DENIED";
            order.MarkAuthorizationStatus(status);
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(
                $"Authorization {authorizationId} is {status} and cannot be renewed or captured. " +
                "The order was not fulfilled; the shopper must authorize payment again.",
                409,
                ex.PrimaryIssue ?? $"AUTHORIZATION_{status}");
        }

        return false;
    }

    private async Task ApplyCaptureAsync(Order order, PayPalCaptureResult capture, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentOperationException("PayPal did not return a capture ID.", 502, "CAPTURE_ID_MISSING");
        }
        if (string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException($"PayPal capture failed with status {capture.Status}.", 422, "CAPTURE_FAILED");
        }

        var capturedAmount = capture.Amount ?? capture.GrossAmount ?? order.Total();
        order.MarkFulfilled(capture.Id, capture.Status, capturedAmount, capture.PayPalFee, capture.NetAmount);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<OrderDetails> BuildOrderDetailsAsync(Order order, CancellationToken cancellationToken)
    {
        var refunds = await _db.PaymentRefunds
            .AsNoTracking()
            .Where(r => r.OrderId == order.Id)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
        return new OrderDetails(order, refunds);
    }

    private async Task<Order?> GetTrackedOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private static bool IsOwner(Order order, string buyerId) =>
        !string.IsNullOrWhiteSpace(buyerId) &&
        string.Equals(order.BuyerId, buyerId, StringComparison.OrdinalIgnoreCase);

    private static bool IsPayerActionRequired(PayPalApiException ex) =>
        ex.HasIssue("PAYER_ACTION_REQUIRED") ||
        string.Equals(ex.Name, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
        (ex.Message?.Contains("PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool IsAuthorizationExpired(PayPalApiException ex)
    {
        if (ex.HasIssue("AUTHORIZATION_EXPIRED")) return true;
        var issue = ex.PrimaryIssue ?? string.Empty;
        if (issue.Contains("AUTHORIZATION", StringComparison.OrdinalIgnoreCase) &&
            issue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return ex.PayPalStatusCode == 422 &&
               (ex.Message?.Contains("authorization has expired", StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private string GetCurrency()
    {
        var currency = (_options.Currency ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentOperationException("PayPal currency is not configured. Set PayPal:Currency.", 500, "CURRENCY_NOT_CONFIGURED");
        }
        return currency.ToUpperInvariant();
    }

    private static Address ToShippingAddress(PaymentAddress? address)
    {
        if (address == null)
        {
            return new Address("123 Main St", "San Jose", "CA", "US", "95131");
        }

        var street = FirstNonEmpty(address.Street, address.AddressLine1) ?? "123 Main St";
        var city = FirstNonEmpty(address.City, address.AdminArea2) ?? "San Jose";
        var state = FirstNonEmpty(address.State, address.AdminArea1) ?? string.Empty;
        var country = FirstNonEmpty(address.CountryCode, address.Country) ?? "US";
        var zip = FirstNonEmpty(address.ZipCode, address.PostalCode) ?? "95131";
        return new Address(street, city, state, country, zip);
    }

    private static PayPalBillingAddress ToBillingAddress(Address address)
    {
        return new PayPalBillingAddress
        {
            AddressLine1 = address.Street,
            City = address.City,
            State = address.State,
            ZipCode = address.ZipCode,
            CountryCode = NormalizeCountryCode(address.Country)
        };
    }

    private static PayPalBillingAddress? MapBillingAddress(PaymentAddress? address)
    {
        if (address == null)
        {
            return null;
        }

        var mapped = new PayPalBillingAddress
        {
            AddressLine1 = FirstNonEmpty(address.AddressLine1, address.Street),
            AddressLine2 = address.AddressLine2,
            City = FirstNonEmpty(address.City, address.AdminArea2),
            State = FirstNonEmpty(address.State, address.AdminArea1),
            ZipCode = FirstNonEmpty(address.ZipCode, address.PostalCode),
            CountryCode = NormalizeCountryCode(FirstNonEmpty(address.CountryCode, address.Country))
        };

        if (string.IsNullOrWhiteSpace(mapped.AddressLine1) &&
            string.IsNullOrWhiteSpace(mapped.City) &&
            string.IsNullOrWhiteSpace(mapped.State) &&
            string.IsNullOrWhiteSpace(mapped.ZipCode) &&
            string.IsNullOrWhiteSpace(mapped.CountryCode))
        {
            return null;
        }

        mapped.CountryCode ??= "US";
        return mapped;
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
        if (trimmed.Equals("United States", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("United States of America", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("USA", StringComparison.OrdinalIgnoreCase))
        {
            return "US";
        }
        return trimmed.Length > 2 ? trimmed[..2].ToUpperInvariant() : "US";
    }

    private static bool HasCardDetails(PaymentCardDetails? card)
    {
        if (card == null) return false;
        return !string.IsNullOrWhiteSpace(card.Number) ||
               !string.IsNullOrWhiteSpace(card.CardNumber) ||
               !string.IsNullOrWhiteSpace(card.Expiry) ||
               !string.IsNullOrWhiteSpace(card.Expiration) ||
               !string.IsNullOrWhiteSpace(card.SecurityCode) ||
               !string.IsNullOrWhiteSpace(card.Cvv) ||
               !string.IsNullOrWhiteSpace(card.Cvc);
    }

    private static NormalizedCard NormalizeCard(PaymentCardDetails card, PayPalBillingAddress? defaultBillingAddress)
    {
        var rawNumber = FirstNonEmpty(card.Number, card.CardNumber) ?? string.Empty;
        var number = new string(rawNumber.Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException("A valid card number is required.", 400, "INVALID_CARD_NUMBER");
        }

        var rawExpiry = FirstNonEmpty(card.Expiry, card.Expiration) ?? string.Empty;
        var expiry = NormalizeExpiry(rawExpiry);

        var rawSecurityCode = FirstNonEmpty(card.SecurityCode, card.Cvv, card.Cvc) ?? string.Empty;
        var securityCode = new string(rawSecurityCode.Where(char.IsDigit).ToArray());
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException("A valid card security code is required.", 400, "INVALID_SECURITY_CODE");
        }

        var name = FirstNonEmpty(card.Name, card.CardholderName) ?? "eShop Shopper";
        var billingAddress = MapBillingAddress(card.BillingAddress) ?? defaultBillingAddress ?? new PayPalBillingAddress { CountryCode = "US" };
        billingAddress.CountryCode ??= "US";

        return new NormalizedCard
        {
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            CardholderName = name,
            BillingAddress = billingAddress
        };
    }

    private static string NormalizeExpiry(string raw)
    {
        var value = raw.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentOperationException("A card expiry date is required.", 400, "INVALID_CARD_EXPIRY");
        }

        Match match;
        if ((match = Regex.Match(value, @"^(\d{4})[-/](\d{1,2})$")).Success)
        {
            var year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (month is < 1 or > 12) throw new PaymentOperationException("A valid card expiry date is required.", 400, "INVALID_CARD_EXPIRY");
            return $"{year:0000}-{month:00}";
        }
        if ((match = Regex.Match(value, @"^(\d{1,2})\s*[-/]\s*(\d{2}|\d{4})$")).Success)
        {
            var month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var year = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (match.Groups[2].Value.Length == 2) year += 2000;
            if (month is < 1 or > 12) throw new PaymentOperationException("A valid card expiry date is required.", 400, "INVALID_CARD_EXPIRY");
            return $"{year:0000}-{month:00}";
        }

        throw new PaymentOperationException("Card expiry must be in MM/YY, MM/YYYY or YYYY-MM format.", 400, "INVALID_CARD_EXPIRY");
    }

    private static string ToMerchantCustomerId(string buyerId)
    {
        // PayPal rejects some characters (notably '@') in merchant_customer_id despite the documented pattern.
        // Use a stable, opaque, pattern-safe identifier instead of the shopper's email address.
        return $"eshop-{ShortHash(buyerId)}";
    }

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..32];
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        return null;
    }

    private static bool TryMatchPaymentReference(string? text, Dictionary<string, int> paymentReferenceToOrderId, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        var value = text.Trim();
        if (paymentReferenceToOrderId.TryGetValue(value, out orderId))
        {
            return true;
        }
        var match = Regex.Match(value, @"ESHOP-ORDER-[0-9a-fA-F]{32}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && paymentReferenceToOrderId.TryGetValue(match.Value, out orderId);
    }

    private static bool IsTransactionAfterOrder(PayPalTransaction transaction, Order order)
    {
        return !transaction.InitiationDate.HasValue ||
               transaction.InitiationDate.Value >= order.OrderDate.AddMinutes(-5);
    }

    private static bool TryExtractOrderId(string? text, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        var value = text.Trim();
        var patterns = new[]
        {
            @"^ESHOP-ORDER-(\d+)(?:$|[-_:])",
            @"^eshop-order-(\d+)(?:$|[-_:])",
            @"^ESHOP-(\d+)(?:$|[-_:])",
            @"^eshop-invoice-(\d+)(?:$|[-_:])",
            @"^eshop-(\d+)(?:$|[-_:])",
            @"^order[-_:](\d+)$",
            @"^(\d+)$"
        };

        foreach (var pattern in patterns)
        {
            var match = Regex.Match(value, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out orderId))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<IDisposable> AcquireOrderLockAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new SemaphoreReleaser(semaphore);
    }

    private sealed class SemaphoreReleaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _released;

        public SemaphoreReleaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            _semaphore.Release();
        }
    }

    private sealed class NormalizedCard
    {
        public string Number { get; set; } = string.Empty;
        public string Expiry { get; set; } = string.Empty;
        public string SecurityCode { get; set; } = string.Empty;
        public string CardholderName { get; set; } = string.Empty;
        public PayPalBillingAddress BillingAddress { get; set; } = new();
    }
}
