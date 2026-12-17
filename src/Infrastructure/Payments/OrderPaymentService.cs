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
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class OrderPaymentService : IOrderPaymentService
{
    private readonly CatalogContext _db;
    private readonly IPaymentGateway _gateway;
    private readonly PayPalSettings _settings;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(
        CatalogContext db,
        IPaymentGateway gateway,
        IOptions<PayPalSettings> settings,
        ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _gateway = gateway;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItemInput> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "A signed-in shopper is required.", "missing_identity");
        }

        if (items is null || items.Count == 0)
        {
            throw new PaymentException(400, "At least one order item is required.", "empty_order");
        }

        if (items.Any(item => item.Quantity <= 0))
        {
            throw new PaymentException(400, "Every order item quantity must be greater than zero.", "invalid_quantity");
        }

        if (shippingAddress is null)
        {
            throw new PaymentException(400, "A shipping address is required.", "missing_shipping_address");
        }

        var catalogIds = items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _db.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var missing = catalogIds.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentException(
                400,
                $"Unknown catalog item id(s): {string.Join(", ", missing)}.",
                "unknown_catalog_item");
        }

        var orderItems = new List<OrderItem>();
        foreach (var item in items)
        {
            var catalogItem = catalogItems.First(c => c.Id == item.CatalogItemId);
            var picture = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : catalogItem.PictureUri;
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, picture);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, item.Quantity));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        order.SetCurrency(_settings.Currency);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Order {OrderId} created for shopper {BuyerId} with total {Total} {Currency}, awaiting payment.",
            order.Id,
            buyerId,
            order.Total(),
            _settings.Currency);
        return order;
    }

    public async Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "A signed-in shopper is required.", "missing_identity");
        }

        var order = await OrderQuery()
            .FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.", "order_not_found");
        }

        if (IsPaidOrBeyond(order.PaymentStatus))
        {
            return order;
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentException(409, "A cancelled order cannot be paid.", "order_cancelled");
        }

        if (input.SavedPaymentMethodId.HasValue && input.Card is not null)
        {
            throw new PaymentException(
                400,
                "Provide either card details or a saved payment method, not both.",
                "ambiguous_payment_source");
        }

        if (!input.SavedPaymentMethodId.HasValue && input.Card is null)
        {
            throw new PaymentException(
                400,
                "Card details or a saved payment method are required.",
                "missing_payment_source");
        }

        SavedPaymentMethod? savedCard = null;
        if (input.SavedPaymentMethodId.HasValue)
        {
            savedCard = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                s => s.Id == input.SavedPaymentMethodId.Value && s.OwnerId == buyerId,
                cancellationToken);
            if (savedCard is null)
            {
                throw new PaymentException(404, "Saved payment method not found.", "payment_method_not_found");
            }
        }

        var normalizedCard = input.Card is null ? null : PaymentInputNormalizer.NormalizeCard(input.Card);
        var requestId = BuildRequestId($"eshop-{orderId}-pay", Guid.NewGuid().ToString("N"));
        var claim = await TryClaimAsync(orderId, "pay", requestId, cancellationToken);
        if (claim is null)
        {
            return await HandleExistingPayClaimAsync(orderId, buyerId, cancellationToken);
        }

        try
        {
            var currency = _settings.Currency;
            var amount = order.Total();
            if (amount <= 0)
            {
                throw new PaymentException(400, "Order total must be greater than zero.", "invalid_order_total");
            }

            order.SetCurrency(currency);
            var description = BuildPaymentMethodDescription(savedCard, normalizedCard);
            order.SetPaymentMethodDescription(description);

            var payPalOrder = await _gateway.CreateOrderAsync(
                orderId,
                amount,
                currency,
                savedCard?.PayPalPaymentTokenId,
                normalizedCard,
                requestId,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(payPalOrder.Id))
            {
                throw new PaymentProviderException(502, "PayPal did not return an order id.", "missing_order_id");
            }

            order.RecordPayPalOrder(payPalOrder.Id!);
            await _db.SaveChangesAsync(cancellationToken);

            if (payPalOrder.PayerActionRequired)
            {
                throw new PaymentException(
                    422,
                    "PayPal requires the shopper to approve this card payment in a browser; this integration does not support a browser approval step.",
                    "payer_action_required");
            }

            if (!string.IsNullOrWhiteSpace(payPalOrder.AuthorizationId))
            {
                order.RecordAuthorization(
                    payPalOrder.Id!,
                    payPalOrder.AuthorizationId!,
                    payPalOrder.AuthorizationStatus ?? "CREATED",
                    ParseDate(payPalOrder.AuthorizationExpiresAt),
                    description);
            }
            else
            {
                var authRequestId = BuildRequestId(requestId, "authorize");
                var authorized = await _gateway.AuthorizeOrderAsync(payPalOrder.Id!, authRequestId, cancellationToken);
                if (authorized.PayerActionRequired)
                {
                    throw new PaymentException(
                        422,
                        "PayPal requires the shopper to approve this card payment in a browser; this integration does not support a browser approval step.",
                        "payer_action_required");
                }

                var authorizationId = authorized.AuthorizationId;
                var authorizationStatus = authorized.AuthorizationStatus;
                var authorizationExpires = authorized.AuthorizationExpiresAt;
                if (string.IsNullOrWhiteSpace(authorizationId))
                {
                    var refreshed = await _gateway.GetOrderAsync(payPalOrder.Id!, cancellationToken);
                    if (refreshed.PayerActionRequired)
                    {
                        throw new PaymentException(
                            422,
                            "PayPal requires the shopper to approve this card payment in a browser; this integration does not support a browser approval step.",
                            "payer_action_required");
                    }

                    authorizationId = refreshed.AuthorizationId;
                    authorizationStatus = refreshed.AuthorizationStatus;
                    authorizationExpires = refreshed.AuthorizationExpiresAt;
                }

                if (string.IsNullOrWhiteSpace(authorizationId))
                {
                    throw new PaymentProviderException(
                        502,
                        "PayPal did not return an authorization id for the order.",
                        "missing_authorization_id");
                }

                order.RecordAuthorization(
                    payPalOrder.Id!,
                    authorizationId!,
                    authorizationStatus ?? "CREATED",
                    ParseDate(authorizationExpires),
                    description);
            }

            claim.MarkCompleted();
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount} {Currency}.",
                orderId,
                order.PayPalOrderId,
                order.PayPalAuthorizationId,
                amount,
                currency);
            return order;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            claim.MarkUnknown();
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveEx)
            {
                _logger.LogWarning(saveEx, "Could not persist unknown pay claim for order {OrderId}.", orderId);
            }

            throw;
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var order = await OrderQuery().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.", "order_not_found");
        }

        if (IsFulfilledOrRefunded(order.PaymentStatus))
        {
            return order;
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentException(409, "A cancelled order cannot be fulfilled.", "order_cancelled");
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(
                409,
                "Order has no authorized payment to capture.",
                "payment_not_authorized");
        }

        var claim = await TryClaimAsync(orderId, "fulfil", BuildRequestId($"eshop-{orderId}-fulfil", Guid.NewGuid().ToString("N")), cancellationToken);
        if (claim is null)
        {
            var current = await OrderQuery().FirstAsync(o => o.Id == orderId, cancellationToken);
            if (IsFulfilledOrRefunded(current.PaymentStatus))
            {
                return current;
            }

            var existingClaim = await _db.PaymentOperationClaims
                .FirstOrDefaultAsync(c => c.OrderId == orderId && c.Operation == "fulfil", cancellationToken);
            if (existingClaim?.Status == "Unknown")
            {
                var settled = await TrySettleCaptureAsync(current, existingClaim, cancellationToken);
                if (settled is not null)
                {
                    return settled;
                }
            }

            throw new PaymentException(409, "A fulfilment for this order is already in progress.", "fulfil_in_progress");
        }

        try
        {
            var currency = order.Currency ?? _settings.Currency;
            var amount = order.Total();
            var authorizationId = order.PayPalAuthorizationId!;

            var authorization = await _gateway.GetAuthorizationAsync(authorizationId, cancellationToken);
            if (IsStatus(authorization.Status, "VOIDED") || IsStatus(authorization.Status, "DENIED"))
            {
                throw new PaymentException(
                    409,
                    $"PayPal authorization {authorizationId} is {authorization.Status} and cannot be captured; the shopper must pay again.",
                    "authorization_not_capturable");
            }

            if (IsExpired(authorization.ExpirationTime))
            {
                authorizationId = await RenewAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
            }

            PayPalCaptureResult capture;
            try
            {
                capture = await _gateway.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    currency,
                    BuildRequestId($"eshop-{orderId}-capture", Guid.NewGuid().ToString("N")),
                    cancellationToken);
            }
            catch (PaymentProviderException ex) when (IsExpiredAuthorizationError(ex))
            {
                authorizationId = await RenewAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
                capture = await _gateway.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    currency,
                    BuildRequestId($"eshop-{orderId}-capture", Guid.NewGuid().ToString("N")),
                    cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(capture.Id))
            {
                throw new PaymentProviderException(502, "PayPal did not return a capture id.", "missing_capture_id");
            }

            if (string.IsNullOrWhiteSpace(capture.CapturedAmount)
                || string.IsNullOrWhiteSpace(capture.FeeAmount)
                || string.IsNullOrWhiteSpace(capture.NetAmount))
            {
                var fetched = await _gateway.GetCaptureAsync(capture.Id!, cancellationToken);
                capture = capture with
                {
                    Status = capture.Status ?? fetched.Status,
                    Currency = capture.Currency ?? fetched.Currency,
                    CapturedAmount = capture.CapturedAmount ?? fetched.CapturedAmount,
                    FeeAmount = capture.FeeAmount ?? fetched.FeeAmount,
                    NetAmount = capture.NetAmount ?? fetched.NetAmount
                };
            }

            var capturedAmount = ParseAmount(capture.CapturedAmount) ?? amount;
            var fee = ParseAmount(capture.FeeAmount) ?? 0m;
            var net = ParseAmount(capture.NetAmount) ?? (capturedAmount - fee);
            order.RecordCapture(
                capture.Id!,
                capture.Status ?? "COMPLETED",
                capturedAmount,
                fee,
                net,
                capture.Currency ?? currency);
            claim.MarkCompleted();
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Order {OrderId} fulfilled: capture {CaptureId}, captured {CapturedAmount} {Currency}, fee {Fee}, net {Net}.",
                orderId,
                order.CapturedPaymentId,
                capturedAmount,
                order.Currency,
                fee,
                net);
            return order;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            var settled = await TrySettleCaptureAsync(order, claim, cancellationToken);
            if (settled is not null)
            {
                return settled;
            }

            claim.MarkUnknown();
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveEx)
            {
                _logger.LogWarning(saveEx, "Could not persist unknown fulfil claim for order {OrderId}.", orderId);
            }

            throw;
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var order = await OrderQuery().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.", "order_not_found");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            return order;
        }

        if (IsFulfilledOrRefunded(order.PaymentStatus))
        {
            throw new PaymentException(
                409,
                "A fulfilled or refunded order cannot be cancelled; use the refunds endpoint instead.",
                "order_already_fulfilled");
        }

        if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment)
        {
            order.RecordVoid(null);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Order {OrderId} cancelled before payment.", orderId);
            return order;
        }

        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(409, "Order has no authorization to release.", "payment_not_authorized");
        }

        var claim = await TryClaimAsync(orderId, "cancel", BuildRequestId($"eshop-{orderId}-cancel", Guid.NewGuid().ToString("N")), cancellationToken);
        if (claim is null)
        {
            var current = await OrderQuery().FirstAsync(o => o.Id == orderId, cancellationToken);
            if (current.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                return current;
            }

            throw new PaymentException(409, "A cancellation for this order is already in progress.", "cancel_in_progress");
        }

        try
        {
            var result = await _gateway.VoidAuthorizationAsync(order.PayPalAuthorizationId!, claim.RequestId, cancellationToken);
            order.RecordVoid(result.Status ?? "VOIDED");
            claim.MarkCompleted();
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Order {OrderId} cancelled and PayPal authorization {AuthorizationId} voided.",
                orderId,
                order.PayPalAuthorizationId);
            return order;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            try
            {
                var authorization = await _gateway.GetAuthorizationAsync(order.PayPalAuthorizationId!, cancellationToken);
                if (IsStatus(authorization.Status, "VOIDED"))
                {
                    order.RecordVoid(authorization.Status);
                    claim.MarkCompleted();
                    await _db.SaveChangesAsync(cancellationToken);
                    return order;
                }
            }
            catch (Exception lookupEx)
            {
                _logger.LogWarning(lookupEx, "Could not settle void outcome for order {OrderId}.", orderId);
            }

            claim.MarkUnknown();
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveEx)
            {
                _logger.LogWarning(saveEx, "Could not persist unknown cancel claim for order {OrderId}.", orderId);
            }

            throw;
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    public async Task<PaymentRefund> RefundOrderAsync(
        int orderId,
        string? buyerId,
        string idempotencyKey,
        decimal? amount,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentException(400, "A refund idempotency key is required.", "missing_idempotency_key");
        }

        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 200)
        {
            throw new PaymentException(400, "The refund idempotency key is too long.", "invalid_idempotency_key");
        }

        var order = await OrderQuery().FirstOrDefaultAsync(
            o => o.Id == orderId && (buyerId == null || o.BuyerId == buyerId),
            cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.", "order_not_found");
        }

        if (!IsFulfilledOrRefunded(order.PaymentStatus))
        {
            throw new PaymentException(
                409,
                "Only fulfilled orders can be refunded.",
                "order_not_fulfilled");
        }

        if (string.IsNullOrWhiteSpace(order.CapturedPaymentId))
        {
            throw new PaymentException(409, "Order has no captured payment to refund.", "missing_capture");
        }

        var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(
            r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            return HandleExistingRefund(existing);
        }

        var refundClaim = await TryClaimAsync(
            orderId,
            "refund",
            BuildRequestId($"eshop-{orderId}-refund-lock", Guid.NewGuid().ToString("N")),
            cancellationToken);
        if (refundClaim is null)
        {
            var raced = await _db.PaymentRefunds.FirstOrDefaultAsync(
                r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey,
                cancellationToken);
            if (raced is not null)
            {
                return HandleExistingRefund(raced);
            }

            throw new PaymentException(409, "Another refund for this order is already in progress.", "refund_in_progress");
        }

        PaymentRefund? refund = null;
        try
        {
            order = await OrderQuery().FirstAsync(o => o.Id == orderId, cancellationToken);
            var captured = order.CapturedAmount ?? 0m;
            var remaining = captured - order.RefundedAmount;
            if (remaining <= 0)
            {
                throw new PaymentException(409, "The order has already been fully refunded.", "already_refunded");
            }

            var refundAmount = amount ?? remaining;
            if (refundAmount <= 0)
            {
                throw new PaymentException(400, "Refund amount must be greater than zero.", "invalid_refund_amount");
            }

            if (refundAmount > remaining)
            {
                throw new PaymentException(
                    409,
                    $"Refund amount {refundAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.",
                    "refund_exceeds_captured");
            }

            var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
            var requestId = BuildRequestId($"eshop-{orderId}-refund", keyHash[..32]);
            refund = new PaymentRefund(orderId, idempotencyKey, refundAmount, requestId);
            _db.PaymentRefunds.Add(refund);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(refund).State = EntityState.Detached;
                refund = null;
                var duplicate = await _db.PaymentRefunds.FirstOrDefaultAsync(
                    r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey,
                    cancellationToken);
                if (duplicate is not null)
                {
                    return HandleExistingRefund(duplicate);
                }

                throw new PaymentException(409, "A refund with this idempotency key is already in progress.", "refund_in_progress");
            }

            var currency = order.Currency ?? _settings.Currency;
            PayPalRefundResult result;
            try
            {
                result = await _gateway.RefundCaptureAsync(
                    order.CapturedPaymentId!,
                    refundAmount,
                    currency,
                    requestId,
                    $"eshop-order-{orderId}",
                    cancellationToken);
            }
            catch (PaymentProviderException ex) when (ex.OutcomeUnknown)
            {
                result = await _gateway.RefundCaptureAsync(
                    order.CapturedPaymentId!,
                    refundAmount,
                    currency,
                    requestId,
                    $"eshop-order-{orderId}",
                    cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(result.Id))
            {
                throw new PaymentProviderException(502, "PayPal did not return a refund id.", "missing_refund_id");
            }

            var actualAmount = ParseAmount(result.Amount) ?? refundAmount;
            var status = string.IsNullOrWhiteSpace(result.Status) ? "COMPLETED" : result.Status!;
            refund.MarkCompleted(result.Id!, status, actualAmount);
            order.RecordRefund(actualAmount, null);
            _db.PaymentOperationClaims.Remove(refundClaim);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Order {OrderId} refunded {RefundAmount} {Currency}: refund {RefundId}, status {Status}, total refunded {RefundedAmount}.",
                orderId,
                actualAmount,
                currency,
                refund.PayPalRefundId,
                status,
                order.RefundedAmount);
            return refund;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            if (refund is not null)
            {
                refund.MarkUnknown();
            }

            refundClaim.MarkUnknown();
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveEx)
            {
                _logger.LogWarning(saveEx, "Could not persist unknown refund state for order {OrderId}.", orderId);
            }

            throw new PaymentException(
                502,
                "The refund outcome is unknown; retry the same idempotency key to reconcile.",
                "refund_outcome_unknown",
                ex.ProviderStatusCode,
                ex.ProviderDebugId,
                true,
                true,
                ex);
        }
        catch (Exception)
        {
            if (refund is not null)
            {
                try
                {
                    _db.PaymentRefunds.Remove(refund);
                }
                catch (InvalidOperationException)
                {
                }
            }

            await ReleaseClaimAsync(refundClaim);
            throw;
        }
    }

    public async Task<IReadOnlyList<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "A signed-in shopper is required.", "missing_identity");
        }

        return await OrderQuery()
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<Order> GetOrderAsync(int orderId, string? buyerId, CancellationToken cancellationToken = default)
    {
        var order = await OrderQuery().FirstOrDefaultAsync(
            o => o.Id == orderId && (buyerId == null || o.BuyerId == buyerId),
            cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.", "order_not_found");
        }

        return order;
    }

    public async Task<IReadOnlyList<PaymentRefund>> GetRefundsAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return await _db.PaymentRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            throw new PaymentException(400, "'from' must be earlier than 'to'.", "invalid_date_range");
        }

        const int maxRangeDays = 31;
        const int pageSize = 500;
        const int maxPages = 500;

        var report = new ReconciliationReport { From = from, To = to };
        var transactions = new List<PayPalTransactionSearchItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pagesFetched = 0;
        int? lastTotalPages = null;
        var cursor = from.ToUniversalTime();
        var end = to.ToUniversalTime();

        while (cursor < end)
        {
            var windowEnd = cursor.AddDays(maxRangeDays);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var startString = cursor.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var endString = windowEnd.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var page = 1;
            while (true)
            {
                if (pagesFetched >= maxPages)
                {
                    report.Truncated = true;
                    break;
                }

                var pageResult = await _gateway.SearchTransactionsAsync(startString, endString, page, pageSize, cancellationToken);
                pagesFetched++;
                lastTotalPages = pageResult.TotalPages ?? lastTotalPages;

                foreach (var item in pageResult.Items)
                {
                    var key = string.Join(
                        "|",
                        item.TransactionId ?? string.Empty,
                        item.EventCode ?? string.Empty,
                        item.PayPalReferenceId ?? string.Empty,
                        item.InitiationDate ?? string.Empty,
                        item.Amount ?? string.Empty,
                        item.Currency ?? string.Empty);
                    if (seen.Add(key))
                    {
                        transactions.Add(item);
                    }
                }

                if (pageResult.Items.Count == 0)
                {
                    break;
                }

                if (pageResult.TotalPages.HasValue && page >= pageResult.TotalPages.Value)
                {
                    break;
                }

                if (!pageResult.TotalPages.HasValue && pageResult.Items.Count < pageSize)
                {
                    break;
                }

                page++;
            }

            if (report.Truncated)
            {
                break;
            }

            var next = windowEnd.AddSeconds(1);
            if (next >= end)
            {
                break;
            }

            cursor = next;
        }

        report.PagesFetched = pagesFetched;
        report.TotalPages = lastTotalPages;

        var orders = await OrderQuery()
            .Where(o =>
                (o.OrderDate >= from && o.OrderDate <= to)
                || (o.AuthorizedAt != null && o.AuthorizedAt >= from && o.AuthorizedAt <= to)
                || (o.FulfilledAt != null && o.FulfilledAt >= from && o.FulfilledAt <= to)
                || (o.CancelledAt != null && o.CancelledAt >= from && o.CancelledAt <= to))
            .OrderBy(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = await _db.PaymentRefunds
            .Where(r => orderIds.Contains(r.OrderId))
            .ToListAsync(cancellationToken);

        var orderRecords = orders.Select(order =>
        {
            var refundIds = refunds
                .Where(r => r.OrderId == order.Id && !string.IsNullOrWhiteSpace(r.PayPalRefundId))
                .Select(r => r.PayPalRefundId!)
                .ToList();
            return new EshopOrderReconciliationRecord
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                Status = order.PaymentStatus.ToString(),
                Total = order.Total(),
                Currency = order.Currency,
                OrderDate = order.OrderDate,
                PayPalOrderId = order.PayPalOrderId,
                PayPalAuthorizationId = order.PayPalAuthorizationId,
                CapturedPaymentId = order.CapturedPaymentId,
                RefundIds = refundIds
            };
        }).ToList();

        var idToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in orderRecords)
        {
            foreach (var id in new[] { record.PayPalOrderId, record.PayPalAuthorizationId, record.CapturedPaymentId })
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    idToOrder[id!] = record.OrderId;
                }
            }

            foreach (var refundId in record.RefundIds)
            {
                idToOrder[refundId] = record.OrderId;
            }
        }

        int? FindMatchedOrder(PayPalTransactionSearchItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.TransactionId) && idToOrder.TryGetValue(item.TransactionId!, out var byTransaction))
            {
                return byTransaction;
            }

            if (!string.IsNullOrWhiteSpace(item.PayPalReferenceId) && idToOrder.TryGetValue(item.PayPalReferenceId!, out var byReference))
            {
                return byReference;
            }

            foreach (var record in orderRecords)
            {
                var marker = $"eshop-order-{record.OrderId}";
                if (string.Equals(item.CustomField, marker, StringComparison.Ordinal))
                {
                    return record.OrderId;
                }

                if (!string.IsNullOrWhiteSpace(item.InvoiceId)
                    && (string.Equals(item.InvoiceId, marker, StringComparison.Ordinal)
                        || item.InvoiceId!.StartsWith(marker + "-", StringComparison.Ordinal)))
                {
                    return record.OrderId;
                }
            }

            return null;
        }

        var transactionRecords = new List<PayPalTransactionRecord>();
        foreach (var item in transactions)
        {
            var matchedOrderId = FindMatchedOrder(item);
            if (matchedOrderId.HasValue)
            {
                var record = orderRecords.FirstOrDefault(o => o.OrderId == matchedOrderId.Value);
                if (record is not null)
                {
                    record.Matched = true;
                }
            }

            transactionRecords.Add(new PayPalTransactionRecord(
                item.TransactionId,
                item.PayPalReferenceId,
                item.ReferenceIdType,
                item.EventCode,
                item.Status,
                item.InitiationDate,
                ParseAmount(item.Amount),
                item.Currency,
                ParseAmount(item.FeeAmount),
                item.InvoiceId,
                item.CustomField,
                item.InstrumentType,
                item.InstrumentSubType,
                matchedOrderId));
        }

        report.PayPalTransactions = transactionRecords;
        report.EshopOrders = orderRecords;
        report.PayPalReturnedNoTransactions = transactionRecords.Count == 0;
        report.UnmatchedPayPalTransactions = transactionRecords.Where(t => !t.MatchedOrderId.HasValue).ToList();

        var paymentOrders = orderRecords
            .Where(o => !string.IsNullOrWhiteSpace(o.CapturedPaymentId) || o.RefundIds.Count > 0)
            .ToList();
        if (report.PayPalReturnedNoTransactions)
        {
            report.UnmatchedEshopOrders = new List<EshopOrderReconciliationRecord>();
            report.Note = "PayPal returned no transactions for this range; reporting can lag live activity, so eShop payments are not classified as gaps.";
        }
        else
        {
            report.UnmatchedEshopOrders = paymentOrders.Where(o => !o.Matched).ToList();
        }

        return report;
    }

    private IQueryable<Order> OrderQuery() => _db.Orders.Include(o => o.OrderItems);

    private async Task<PaymentOperationClaim?> TryClaimAsync(
        int orderId,
        string operation,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (_db.PaymentOperationClaims.Local.Any(c => c.OrderId == orderId && c.Operation == operation))
        {
            return null;
        }

        var claim = new PaymentOperationClaim(orderId, operation, requestId);
        try
        {
            _db.PaymentOperationClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            try
            {
                _db.Entry(claim).State = EntityState.Detached;
            }
            catch (InvalidOperationException)
            {
            }

            return null;
        }
    }

    private async Task ReleaseClaimAsync(PaymentOperationClaim? claim)
    {
        if (claim is null)
        {
            return;
        }

        try
        {
            if (_db.Entry(claim).State != EntityState.Detached)
            {
                _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release {Operation} claim for order {OrderId}.", claim.Operation, claim.OrderId);
        }
    }

    private async Task<Order> HandleExistingPayClaimAsync(int orderId, string buyerId, CancellationToken cancellationToken)
    {
        var order = await OrderQuery().FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.", "order_not_found");
        }

        if (IsPaidOrBeyond(order.PaymentStatus))
        {
            return order;
        }

        var claim = await _db.PaymentOperationClaims
            .FirstOrDefaultAsync(c => c.OrderId == orderId && c.Operation == "pay", cancellationToken);
        if (claim?.Status == "Unknown" && !string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            try
            {
                var refreshed = await _gateway.GetOrderAsync(order.PayPalOrderId!, cancellationToken);
                if (refreshed.PayerActionRequired)
                {
                    throw new PaymentException(
                        422,
                        "PayPal requires the shopper to approve this card payment in a browser; this integration does not support a browser approval step.",
                        "payer_action_required");
                }

                var authorizationId = refreshed.AuthorizationId;
                var authorizationStatus = refreshed.AuthorizationStatus;
                var authorizationExpires = refreshed.AuthorizationExpiresAt;
                if (string.IsNullOrWhiteSpace(authorizationId))
                {
                    var authorized = await _gateway.AuthorizeOrderAsync(
                        order.PayPalOrderId!,
                        BuildRequestId(claim.RequestId, "authorize"),
                        cancellationToken);
                    authorizationId = authorized.AuthorizationId;
                    authorizationStatus = authorized.AuthorizationStatus;
                    authorizationExpires = authorized.AuthorizationExpiresAt;
                }

                if (!string.IsNullOrWhiteSpace(authorizationId))
                {
                    order.RecordAuthorization(
                        order.PayPalOrderId!,
                        authorizationId!,
                        authorizationStatus ?? "CREATED",
                        ParseDate(authorizationExpires),
                        order.PaymentMethodDescription);
                    claim.MarkCompleted();
                    await _db.SaveChangesAsync(cancellationToken);
                    return order;
                }
            }
            catch (PaymentException ex) when (ex.StatusCode == 422)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not settle unknown pay claim for order {OrderId}.", orderId);
            }
        }

        throw new PaymentException(409, "A payment for this order is already in progress.", "payment_in_progress");
    }

    private async Task<string> RenewAuthorizationAsync(
        Order order,
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var reauthorized = await _gateway.ReauthorizeAsync(
                authorizationId,
                amount,
                currency,
                BuildRequestId($"eshop-{order.Id}-reauth", Guid.NewGuid().ToString("N")),
                cancellationToken);
            var newAuthorizationId = string.IsNullOrWhiteSpace(reauthorized.Id) ? authorizationId : reauthorized.Id!;
            order.UpdateAuthorization(newAuthorizationId, reauthorized.Status ?? "CREATED", ParseDate(reauthorized.ExpirationTime));
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Renewed stale authorization {OldAuthorizationId} to {NewAuthorizationId} for order {OrderId}.",
                authorizationId,
                newAuthorizationId,
                order.Id);
            return newAuthorizationId;
        }
        catch (PaymentProviderException ex) when (ex.ProviderStatusCode is 400 or 404 or 409 or 422)
        {
            throw new PaymentException(
                409,
                $"Authorization {authorizationId} is stale and PayPal could not renew it ({ex.Message}). The operator must obtain a new payment authorization from the shopper before fulfilling order {order.Id}.",
                "authorization_expired_unrenewable",
                ex.ProviderStatusCode,
                ex.ProviderDebugId,
                true,
                false,
                ex);
        }
    }

    private async Task<Order?> TrySettleCaptureAsync(
        Order order,
        PaymentOperationClaim claim,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            return null;
        }

        try
        {
            var refreshed = await _gateway.GetOrderAsync(order.PayPalOrderId!, cancellationToken);
            if (string.IsNullOrWhiteSpace(refreshed.CaptureId))
            {
                return null;
            }

            var capturedAmount = ParseAmount(refreshed.CaptureAmount) ?? order.Total();
            var fee = ParseAmount(refreshed.CaptureFeeAmount) ?? 0m;
            var net = ParseAmount(refreshed.CaptureNetAmount) ?? (capturedAmount - fee);
            order.RecordCapture(
                refreshed.CaptureId!,
                refreshed.CaptureStatus ?? "COMPLETED",
                capturedAmount,
                fee,
                net,
                refreshed.CaptureCurrency ?? order.Currency ?? _settings.Currency);
            claim.MarkCompleted();
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Settled capture for order {OrderId} from PayPal order state: capture {CaptureId}.",
                order.Id,
                order.CapturedPaymentId);
            return order;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not settle capture for order {OrderId} from PayPal order state.", order.Id);
            return null;
        }
    }

    private static PaymentRefund HandleExistingRefund(PaymentRefund refund)
    {
        if (string.Equals(refund.Status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            return refund;
        }

        if (string.Equals(refund.Status, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentException(
                502,
                "The refund outcome is unknown; retry the same idempotency key to reconcile.",
                "refund_outcome_unknown",
                outcomeUnknown: true);
        }

        throw new PaymentException(409, "A refund with this idempotency key is already in progress.", "refund_in_progress");
    }

    private static bool IsPaidOrBeyond(OrderPaymentStatus status) =>
        status is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Fulfilled
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded;

    private static bool IsFulfilledOrRefunded(OrderPaymentStatus status) =>
        status is OrderPaymentStatus.Fulfilled
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded;

    private static bool IsStatus(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsExpired(string? expirationTime)
    {
        var parsed = ParseDate(expirationTime);
        return parsed.HasValue && parsed.Value <= DateTimeOffset.UtcNow;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static decimal? ParseAmount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static bool IsExpiredAuthorizationError(PaymentProviderException ex)
    {
        if (ex.ProviderIssues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return ex.Message.Contains("expired", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildPaymentMethodDescription(SavedPaymentMethod? savedCard, CardDetailsInput? card)
    {
        if (savedCard is not null)
        {
            var brand = string.IsNullOrWhiteSpace(savedCard.Brand) ? "Card" : savedCard.Brand!;
            return $"{brand} ending {savedCard.Last4}";
        }

        if (card is not null)
        {
            var last4 = card.Number.Length >= 4 ? card.Number[^4..] : card.Number;
            var brand = string.IsNullOrWhiteSpace(card.Brand) ? "Card" : card.Brand!;
            return $"{brand} ending {last4}";
        }

        return "Card";
    }

    private static string BuildRequestId(string prefix, string unique)
    {
        var candidate = $"{prefix}-{unique}";
        if (candidate.Length <= 108)
        {
            return candidate;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate))).ToLowerInvariant();
        var trimmedPrefix = prefix.Length > 70 ? prefix[..70] : prefix;
        return $"{trimmedPrefix}-{hash[..32]}";
    }

    private static bool IsDuplicateKey(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var message = current.Message ?? string.Empty;
            if (message.Contains("same key", StringComparison.OrdinalIgnoreCase)
                || message.Contains("already been added", StringComparison.OrdinalIgnoreCase)
                || message.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
