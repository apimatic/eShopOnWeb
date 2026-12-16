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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService : IPaymentService
{
    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalClient payPal, IOptions<PayPalSettings> settings, KeyedLock locks, ILogger<PaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _settings = settings.Value;
        _locks = locks;
        _logger = logger;
    }

    public async Task<OrderResponse> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("The caller identity is missing.");
        }
        var itemInputs = request.Items != null && request.Items.Count > 0 ? request.Items : request.OrderItems;
        if (itemInputs == null || itemInputs.Count == 0)
        {
            throw new PaymentValidationException("At least one catalog item is required.");
        }

        var requestedQuantities = new Dictionary<int, int>();
        var orderOfIds = new List<int>();
        foreach (var item in itemInputs)
        {
            var catalogItemId = item.CatalogItemId != 0 ? item.CatalogItemId : item.Id;
            var quantity = item.Quantity != 0 ? item.Quantity : (item.Units ?? item.Qty ?? 0);
            if (catalogItemId <= 0)
            {
                throw new PaymentValidationException("Each order item must have a valid catalogItemId.");
            }
            if (quantity <= 0)
            {
                throw new PaymentValidationException($"Quantity for catalog item {catalogItemId} must be greater than zero.");
            }
            if (!requestedQuantities.ContainsKey(catalogItemId))
            {
                orderOfIds.Add(catalogItemId);
                requestedQuantities[catalogItemId] = 0;
            }
            requestedQuantities[catalogItemId] += quantity;
        }

        var catalogItemIds = requestedQuantities.Keys.ToList();
        var catalogItems = await _db.CatalogItems.Where(i => catalogItemIds.Contains(i.Id)).ToListAsync(cancellationToken);
        var missing = catalogItemIds.Where(id => catalogItems.All(i => i.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentValidationException($"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var items = new List<OrderItem>();
        foreach (var catalogItemId in orderOfIds)
        {
            var catalogItem = catalogItems.First(i => i.Id == catalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri) ? "placeholder.png" : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            items.Add(new OrderItem(itemOrdered, catalogItem.Price, requestedQuantities[catalogItemId]));
        }

        var address = NormalizeOrderAddress(request.ShipToAddress ?? request.ShippingAddress);
        var order = new Order(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        return BuildOrderResponse(order);
    }

    public async Task<OrderResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        using var lease = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }
        if (!string.Equals(order.BuyerId, buyerId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Voided)
        {
            throw new PaymentConflictException("ORDER_CANCELLED", "This order has been cancelled and cannot be paid.");
        }
        if (order.PaymentStatus is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return BuildOrderResponse(order);
        }

        var currency = _settings.GetCurrency();
        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0)
        {
            throw new PaymentValidationException("The order total must be greater than zero.");
        }

        PayPalCardRequest cardRequest;
        var savedCardId = request.PaymentMethodId ?? request.SavedPaymentMethodId ?? request.SavedCardId;
        if (savedCardId.HasValue)
        {
            var paymentMethod = await _db.PaymentMethods.FirstOrDefaultAsync(p => p.Id == savedCardId.Value && p.BuyerId == buyerId, cancellationToken);
            if (paymentMethod == null)
            {
                throw new PaymentNotFoundException("The saved payment method was not found.");
            }
            if (string.IsNullOrWhiteSpace(paymentMethod.CardId))
            {
                throw new PaymentConflictException("PAYMENT_METHOD_UNAVAILABLE", "The saved payment method cannot be used because it has no PayPal vault token.");
            }
            cardRequest = new PayPalCardRequest
            {
                VaultId = paymentMethod.CardId
            };
        }
        else
        {
            var cardInput = request.Card ?? request.CardDetails ?? request;
            var card = NormalizeCard(cardInput);
            cardRequest = new PayPalCardRequest
            {
                Name = card.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = card.BillingAddress
            };
        }

        var attempt = order.BeginPaymentAttempt(currency);
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            var createRequest = new PayPalCreateOrderRequest
            {
                Intent = "AUTHORIZE",
                PurchaseUnits = new List<PayPalPurchaseUnitRequest>
                {
                    new()
                    {
                        ReferenceId = $"order-{order.Id}",
                        Amount = BuildMoney(total, currency),
                        Description = $"eShopOnWeb order {order.Id}",
                        CustomId = $"ESW-{order.Id}-{order.PaymentKey[..8]}",
                        InvoiceId = $"ESW-{order.Id}-{order.PaymentKey[..8]}-{attempt}"
                    }
                }
            };
            PayPalOrderResponse created;
            try
            {
                created = await _payPal.CreateOrderAsync(createRequest, $"esw-create-{order.PaymentKey}-{attempt}", cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException("create order", ex);
            }
            if (created == null || string.IsNullOrWhiteSpace(created.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_CREATE_FAILED", "PayPal did not return an order id.");
            }
            order.SetPayPalOrder(created.Id!);
            await _db.SaveChangesAsync(cancellationToken);
        }

        PayPalOrderResponse authorizeResponse;
        try
        {
            authorizeResponse = await _payPal.AuthorizeOrderAsync(
                order.PayPalOrderId!,
                new PayPalAuthorizeOrderRequest { PaymentSource = new PayPalPaymentSource { Card = cardRequest } },
                $"esw-pay-{order.PaymentKey}-{attempt}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            order.ClearPayPalOrder();
            await _db.SaveChangesAsync(cancellationToken);
            throw MapPayPalException("authorization", ex);
        }

        if (authorizeResponse == null)
        {
            throw new PaymentOperationException(502, "PAYPAL_AUTHORIZE_FAILED", "PayPal returned an empty authorization response.");
        }
        if (string.Equals(authorizeResponse.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            authorizeResponse.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true)
        {
            throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED", "PayPal requires the shopper to approve this payment in a browser. This API does not support payer approval round-trips.");
        }

        var authorization = FindAuthorization(authorizeResponse);
        if (authorization == null && !string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            var fullOrder = await _payPal.GetOrderAsync(order.PayPalOrderId!, cancellationToken);
            if (fullOrder != null && (string.Equals(fullOrder.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                fullOrder.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true))
            {
                throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED", "PayPal requires the shopper to approve this payment in a browser. This API does not support payer approval round-trips.");
            }
            authorization = FindAuthorization(fullOrder);
        }
        if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentOperationException(422, "AUTHORIZATION_FAILED", $"PayPal did not return an authorization for this order (order status: {authorizeResponse.Status ?? "unknown"}).");
        }
        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "AUTHORIZATION_FAILED", $"PayPal did not authorize the payment (authorization status: {authorization.Status}).");
        }

        var authorizedAt = ParseDate(authorization.CreateTime) ?? DateTimeOffset.UtcNow;
        var expiresAt = ParseDate(authorization.ExpirationTime);
        order.MarkAuthorized(authorization.Id!, authorization.Status ?? "CREATED", authorizedAt, expiresAt);
        await _db.SaveChangesAsync(cancellationToken);
        return BuildOrderResponse(order);
    }

    public async Task<OrderResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var lease = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }
        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentConflictException("ORDER_CANCELLED", "A cancelled order cannot be fulfilled.");
        }
        if (order.Status == OrderStatus.Fulfilled && !string.IsNullOrWhiteSpace(order.CaptureId))
        {
            return BuildOrderResponse(order);
        }
        if (order.PaymentStatus != PaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentConflictException("ORDER_NOT_AUTHORIZED", "The order must be authorized (paid) before it can be fulfilled.");
        }

        var currency = order.Currency ?? _settings.GetCurrency();
        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);

        if (IsAuthorizationStale(order))
        {
            await ReauthorizeAsync(order, total, currency, cancellationToken);
        }

        PayPalCapture capture;
        try
        {
            capture = await CaptureAuthorizationAsync(order, total, currency, $"esw-capture-{order.PaymentKey}", cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.IsAuthorizationExpiredOrInvalid && !order.AuthorizationReauthorized)
        {
            await ReauthorizeAsync(order, total, currency, cancellationToken);
            try
            {
                capture = await CaptureAuthorizationAsync(order, total, currency, $"esw-capture-{order.PaymentKey}-reauth", cancellationToken);
            }
            catch (PayPalApiException retryEx) when (retryEx.IsAuthorizationExpiredOrInvalid)
            {
                throw AuthorizationNotRenewable(order, retryEx);
            }
            catch (PayPalApiException retryEx)
            {
                throw MapPayPalException("capture", retryEx);
            }
        }
        catch (PayPalApiException ex) when (ex.IsAuthorizationExpiredOrInvalid)
        {
            throw AuthorizationNotRenewable(order, ex);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("capture", ex);
        }

        if (capture == null || string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_CAPTURE_FAILED", "PayPal did not return a capture id.");
        }

        if (capture.SellerReceivableBreakdown == null)
        {
            try
            {
                var fullCapture = await _payPal.GetCaptureAsync(capture.Id!, cancellationToken);
                if (fullCapture != null)
                {
                    capture.SellerReceivableBreakdown = fullCapture.SellerReceivableBreakdown;
                    capture.Status ??= fullCapture.Status;
                    capture.Amount ??= fullCapture.Amount;
                }
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning("Could not enrich capture {CaptureId} from PayPal: {ErrorName}", capture.Id, ex.ErrorName);
            }
        }

        var breakdown = capture.SellerReceivableBreakdown;
        var capturedAmount = ParseMoney(capture.Amount?.Value)
            ?? ParseMoney(breakdown?.GrossAmount?.Value)
            ?? total;
        var payPalFee = ParseMoney(breakdown?.PayPalFee?.Value);
        var netAmount = ParseMoney(breakdown?.NetAmount?.Value);
        var captureCurrency = capture.Amount?.CurrencyCode ?? breakdown?.GrossAmount?.CurrencyCode ?? currency;

        order.MarkCaptured(capture.Id!, capture.Status ?? "COMPLETED", capturedAmount, payPalFee, netAmount, captureCurrency, DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(cancellationToken);
        return BuildOrderResponse(order);
    }

    public async Task<OrderResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var lease = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }
        if (order.Status == OrderStatus.Cancelled)
        {
            return BuildOrderResponse(order);
        }
        if (order.Status == OrderStatus.Fulfilled || order.CapturedAmount > 0 ||
            order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            throw new PaymentConflictException("ORDER_ALREADY_FULFILLED", "A fulfilled order cannot be cancelled. Use the refunds endpoint instead.");
        }

        if (order.PaymentStatus == PaymentStatus.Authorized && !string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            try
            {
                await _payPal.VoidAuthorizationAsync(order.AuthorizationId!, $"esw-void-{order.PaymentKey}", cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                var text = ((ex.ErrorName ?? string.Empty) + " " + ex.Message + " " + string.Join(" ", ex.Issues)).ToUpperInvariant();
                if (text.Contains("CAPTURED"))
                {
                    throw new PaymentConflictException("ORDER_ALREADY_FULFILLED", "PayPal reports that this authorization has already been captured. Use the refunds endpoint instead.");
                }
                if (!(text.Contains("ALREADY_VOIDED") || text.Contains("VOIDED")))
                {
                    throw MapPayPalException("void authorization", ex);
                }
            }
            order.MarkVoided();
        }
        else
        {
            order.MarkCancelled();
        }

        await _db.SaveChangesAsync(cancellationToken);
        return BuildOrderResponse(order);
    }

    public async Task<RefundResponse> RefundOrderAsync(string buyerId, int orderId, RefundOrderRequest request, string? headerIdempotencyKey, CancellationToken cancellationToken)
    {
        using var lease = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        var idempotencyKey = request.IdempotencyKey ?? request.RefundKey ?? request.Key ?? headerIdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentValidationException("An idempotency key is required for refunds.");
        }
        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 256)
        {
            throw new PaymentValidationException("The idempotency key must be 256 characters or fewer.");
        }

        var existing = order.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing != null)
        {
            return BuildRefundResponse(order, existing);
        }

        if (order.CapturedAmount <= 0 || string.IsNullOrWhiteSpace(order.CaptureId) ||
            order.PaymentStatus is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
        {
            throw new PaymentConflictException("ORDER_NOT_CAPTURED", "Only a fulfilled order with a captured payment can be refunded.");
        }

        var currency = order.Currency ?? _settings.GetCurrency();
        var remaining = decimal.Round(order.CapturedAmount - order.RefundedAmount, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0)
        {
            throw new PaymentConflictException("ORDER_FULLY_REFUNDED", "The captured payment has already been fully refunded.");
        }

        decimal refundAmount;
        if (request.Amount.HasValue)
        {
            refundAmount = decimal.Round(request.Amount.Value, 2, MidpointRounding.AwayFromZero);
            if (refundAmount <= 0)
            {
                throw new PaymentValidationException("The refund amount must be greater than zero.");
            }
            if (refundAmount > remaining)
            {
                throw new PaymentConflictException("REFUND_EXCEEDS_CAPTURED_AMOUNT", $"Refund amount {FormatAmount(refundAmount)} {currency} exceeds the remaining refundable amount {FormatAmount(remaining)} {currency}.");
            }
        }
        else
        {
            refundAmount = remaining;
        }

        var reason = request.Reason ?? request.NoteToPayer;
        if (reason != null && reason.Length > 255)
        {
            throw new PaymentValidationException("The refund reason must be 255 characters or fewer.");
        }

        PayPalRefund payPalRefund;
        try
        {
            payPalRefund = await _payPal.RefundCaptureAsync(
                order.CaptureId!,
                new PayPalRefundRequest
                {
                    Amount = BuildMoney(refundAmount, currency),
                    NoteToPayer = string.IsNullOrWhiteSpace(reason) ? null : reason
                },
                BuildRefundRequestId(order.PaymentKey, idempotencyKey),
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("refund", ex);
        }

        if (payPalRefund == null || string.IsNullOrWhiteSpace(payPalRefund.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_REFUND_FAILED", "PayPal did not return a refund id.");
        }
        var refundStatus = payPalRefund.Status ?? "COMPLETED";
        if (string.Equals(refundStatus, "FAILED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(refundStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "REFUND_FAILED", $"PayPal reported the refund as {refundStatus}.");
        }

        var actualAmount = ParseMoney(payPalRefund.Amount?.Value) ?? refundAmount;
        var localRefund = new PaymentRefund(
            order.Id,
            payPalRefund.Id!,
            actualAmount,
            payPalRefund.Amount?.CurrencyCode ?? currency,
            refundStatus,
            idempotencyKey,
            string.IsNullOrWhiteSpace(reason) ? null : reason);
        order.AddRefund(localRefund);
        _db.PaymentRefunds.Add(localRefund);
        await _db.SaveChangesAsync(cancellationToken);

        return BuildRefundResponse(order, localRefund);
    }

    public async Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var response = new MyOrdersResponse();
        response.Orders.AddRange(orders.Select(BuildOrderResponse));
        response.Count = response.Orders.Count;
        return response;
    }

    public async Task<ReconciliationResponse> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (fromUtc > toUtc)
        {
            throw new PaymentValidationException("'from' must be earlier than or equal to 'to'.");
        }

        var allTransactions = new List<PayPalTransactionDetail>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var windowStart = fromUtc;
        while (windowStart <= toUtc)
        {
            var windowEnd = windowStart.AddDays(31);
            if (windowEnd > toUtc)
            {
                windowEnd = toUtc;
            }
            if (windowEnd <= windowStart)
            {
                windowEnd = windowStart.AddSeconds(1);
            }

            var startText = windowStart.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var endText = windowEnd.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            const int pageSize = 500;
            var page = 1;
            while (true)
            {
                PayPalTransactionSearchResponse search;
                try
                {
                    search = await _payPal.SearchTransactionsAsync(startText, endText, page, pageSize, cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException("transaction search", ex);
                }
                var details = search.TransactionDetails ?? new List<PayPalTransactionDetail>();
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    var key = string.Join("|", info?.TransactionId, info?.TransactionInitiationDate, info?.TransactionEventCode, info?.TransactionStatus, info?.TransactionAmount?.Value, info?.TransactionAmount?.CurrencyCode);
                    if (seen.Add(key))
                    {
                        allTransactions.Add(detail);
                    }
                }

                var totalPages = search.TotalPages ?? 0;
                if (details.Count == 0)
                {
                    break;
                }
                if (totalPages > 0 && page >= totalPages)
                {
                    break;
                }
                if (totalPages == 0 && details.Count < pageSize)
                {
                    break;
                }
                if (page >= 10000)
                {
                    break;
                }
                page++;
            }

            if (windowEnd >= toUtc)
            {
                break;
            }
            windowStart = windowEnd.AddSeconds(1);
        }

        var orders = await _db.Orders
            .Include(o => o.Refunds)
            .ToListAsync(cancellationToken);

        var orderIndex = BuildOrderIndex(orders);
        var prefixIndex = BuildOrderPrefixIndex(orders);
        var matchedOrderIds = new HashSet<int>();
        var response = new ReconciliationResponse
        {
            From = fromUtc,
            To = toUtc,
            Currency = TryGetCurrency()
        };

        foreach (var detail in allTransactions)
        {
            var info = detail.TransactionInfo;
            var matchedOrderId = MatchOrder(info, orderIndex, prefixIndex);
            if (matchedOrderId.HasValue)
            {
                matchedOrderIds.Add(matchedOrderId.Value);
            }
            response.PaypalTransactions.Add(MapPaypalTransaction(detail, matchedOrderId));
        }

        bool InRange(DateTimeOffset value) => value >= fromUtc && value <= toUtc;
        var inRangeOrders = orders.Where(o =>
            InRange(o.OrderDate) ||
            (o.PaidAt.HasValue && InRange(o.PaidAt.Value)) ||
            (o.FulfilledAt.HasValue && InRange(o.FulfilledAt.Value)) ||
            (o.CancelledAt.HasValue && InRange(o.CancelledAt.Value))).ToList();

        var matchedTransactionsByOrder = allTransactions
            .Where(t => t.TransactionInfo != null)
            .GroupBy(t => MatchOrder(t.TransactionInfo, orderIndex, prefixIndex))
            .Where(g => g.Key.HasValue)
            .ToDictionary(g => g.Key!.Value, g => g.Select(t => t.TransactionInfo!).ToList());

        foreach (var detail in allTransactions)
        {
            var info = detail.TransactionInfo;
            var matchedOrderId = MatchOrder(info, orderIndex, prefixIndex);
            if (!matchedOrderId.HasValue)
            {
                response.OnlyInPaypal.Add(MapPaypalTransaction(detail, null));
                continue;
            }
            var order = orders.First(o => o.Id == matchedOrderId.Value);
            response.Matched.Add(new ReconciliationMatch
            {
                OrderId = order.Id,
                TransactionId = info?.TransactionId,
                PaypalReferenceId = info?.PayPalReferenceId,
                TransactionEventCode = info?.TransactionEventCode,
                TransactionStatus = info?.TransactionStatus,
                TransactionAmount = ParseMoney(info?.TransactionAmount?.Value),
                Currency = info?.TransactionAmount?.CurrencyCode,
                OrderPaymentStatus = order.PaymentStatus.ToString(),
                OrderCapturedAmount = order.CapturedAmount
            });
        }

        var relevantOrders = orders
            .Where(o => inRangeOrders.Any(r => r.Id == o.Id) || matchedOrderIds.Contains(o.Id))
            .OrderBy(o => o.Id)
            .ToList();
        foreach (var order in relevantOrders)
        {
            var matchedTransactions = matchedTransactionsByOrder.TryGetValue(order.Id, out var txList) ? txList : new List<PayPalTransactionInfo>();
            response.EshopOrders.Add(MapEshopOrder(order, matchedTransactions));
        }

        foreach (var order in inRangeOrders.Where(o => !matchedOrderIds.Contains(o.Id)).OrderBy(o => o.Id))
        {
            response.OnlyInEshop.Add(MapEshopOrder(order, new List<PayPalTransactionInfo>()));
        }

        response.PaypalTransactionCount = response.PaypalTransactions.Count;
        response.EshopOrderCount = response.EshopOrders.Count;
        return response;
    }

    public async Task<PaymentMethodResponse> SavePaymentMethodAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken)
    {
        var card = NormalizeCard(request.Card ?? request);
        var vaultRequest = new PayPalVaultPaymentTokenRequest
        {
            PaymentSource = new PayPalPaymentSource
            {
                Card = new PayPalCardRequest
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = card.BillingAddress
                }
            }
        };

        PayPalVaultPaymentTokenResponse vaultResponse;
        try
        {
            vaultResponse = await _payPal.CreatePaymentTokenAsync(vaultRequest, $"esw-vault-{Guid.NewGuid():N}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("save card", ex);
        }

        if (vaultResponse == null || string.IsNullOrWhiteSpace(vaultResponse.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_VAULT_FAILED", "PayPal did not return a saved card token id.");
        }

        var cardResponse = vaultResponse.PaymentSource?.Card;
        var paymentMethod = new PaymentMethod(
            buyerId,
            vaultResponse.Id!,
            cardResponse?.LastDigits,
            cardResponse?.Brand,
            cardResponse?.Expiry ?? card.Expiry,
            cardResponse?.Name ?? card.Name,
            request.Alias);
        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
        return BuildPaymentMethodResponse(paymentMethod);
    }

    public async Task<PaymentMethodsResponse> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _db.PaymentMethods
            .Where(p => p.BuyerId == buyerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);
        var response = new PaymentMethodsResponse();
        response.PaymentMethods.AddRange(methods.Select(BuildPaymentMethodResponse));
        response.Count = response.PaymentMethods.Count;
        return response;
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        using var lease = await _locks.AcquireAsync($"payment-method-{paymentMethodId}", cancellationToken);
        var paymentMethod = await _db.PaymentMethods.FirstOrDefaultAsync(p => p.Id == paymentMethodId && p.BuyerId == buyerId, cancellationToken);
        if (paymentMethod == null)
        {
            throw new PaymentNotFoundException($"Saved payment method {paymentMethodId} was not found.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPal.DeletePaymentTokenAsync(paymentMethod.CardId!, cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.StatusCode == 404)
            {
                // Already removed from PayPal's vault; continue with local deletion.
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException("delete card", ex);
            }
        }

        _db.PaymentMethods.Remove(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private static PayPalAuthorization? FindAuthorization(PayPalOrderResponse? response)
    {
        return response?.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? new List<PayPalAuthorization>())
            .FirstOrDefault();
    }

    private async Task ReauthorizeAsync(Order order, decimal amount, string currency, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentConflictException("AUTHORIZATION_NOT_RENEWABLE", "The order has no PayPal authorization that can be renewed.");
        }
        if (order.AuthorizationReauthorized)
        {
            throw new PaymentConflictException("AUTHORIZATION_NOT_RENEWABLE", $"PayPal authorization {order.AuthorizationId} has expired and cannot be reauthorized again. Cancel the order or collect a new payment; no funds were captured.");
        }

        try
        {
            var reauthorized = await _payPal.ReauthorizeAsync(
                order.AuthorizationId!,
                new PayPalReauthorizeRequest { Amount = BuildMoney(amount, currency) },
                $"esw-reauth-{order.PaymentKey}-{order.PaymentAttempts}",
                cancellationToken);
            if (reauthorized == null || string.IsNullOrWhiteSpace(reauthorized.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_REAUTHORIZE_FAILED", "PayPal did not return a reauthorized payment id.");
            }
            var authorizedAt = ParseDate(reauthorized.CreateTime) ?? DateTimeOffset.UtcNow;
            order.MarkReauthorized(reauthorized.Id!, reauthorized.Status ?? "CREATED", authorizedAt, ParseDate(reauthorized.ExpirationTime));
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode is 400 or 404 or 409 or 422)
        {
            throw AuthorizationNotRenewable(order, ex);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("reauthorization", ex);
        }
    }

    private static PaymentConflictException AuthorizationNotRenewable(Order order, PayPalApiException ex)
    {
        var reason = string.IsNullOrWhiteSpace(ex.ErrorName) ? ex.Message : $"{ex.ErrorName}: {ex.Message}";
        return new PaymentConflictException(
            "AUTHORIZATION_NOT_RENEWABLE",
            $"PayPal authorization {order.AuthorizationId} is stale and can no longer be renewed ({reason}). It is likely older than 29 days or has already been reauthorized. Cancel the order or collect a new payment; no funds were captured.");
    }

    private Task<PayPalCapture> CaptureAuthorizationAsync(Order order, decimal amount, string currency, string requestId, CancellationToken cancellationToken)
    {
        return _payPal.CaptureAuthorizationAsync(
            order.AuthorizationId!,
            new PayPalCaptureRequest
            {
                Amount = BuildMoney(amount, currency),
                FinalCapture = true,
                InvoiceId = $"ESW-{order.Id}-{order.PaymentKey[..8]}"
            },
            requestId,
            cancellationToken);
    }

    private static bool IsAuthorizationStale(Order order)
    {
        var now = DateTimeOffset.UtcNow;
        if (order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= now)
        {
            return true;
        }
        if (order.AuthorizationCreatedAt.HasValue && now > order.AuthorizationCreatedAt.Value.AddDays(3))
        {
            return true;
        }
        return false;
    }

    private static PaymentOperationException MapPayPalException(string action, PayPalApiException ex)
    {
        var detail = string.IsNullOrWhiteSpace(ex.ErrorName) ? ex.Message : $"{ex.ErrorName}: {ex.Message}";
        if (!string.IsNullOrWhiteSpace(ex.DebugId))
        {
            detail += $" (PayPal debug id {ex.DebugId})";
        }
        var status = ex.StatusCode switch
        {
            401 or 403 => 502,
            400 or 422 => 422,
            404 => 404,
            409 => 409,
            _ => 502
        };
        var code = status == 409 ? "PAYPAL_CONFLICT" : status == 404 ? "PAYPAL_NOT_FOUND" : "PAYPAL_ERROR";
        return new PaymentOperationException(status, code, $"PayPal {action} failed: {detail}");
    }

    private OrderResponse BuildOrderResponse(Order order)
    {
        var currency = order.Currency ?? TryGetCurrency();
        var remaining = order.CapturedAmount > 0 ? Math.Max(0, order.CapturedAmount - order.RefundedAmount) : 0;
        var refunds = order.Refunds.OrderBy(r => r.Id).Select(r => BuildRefundResponse(order, r)).ToList();
        var payment = new PaymentStateResponse
        {
            Provider = "PayPal",
            Currency = currency,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationCreatedAt = order.AuthorizationCreatedAt,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizationReauthorized = order.AuthorizationReauthorized,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = remaining,
            PaidAt = order.PaidAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Refunds = refunds
        };

        return new OrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = currency,
            OrderDate = order.OrderDate,
            Items = order.OrderItems.Select(i => new OrderItemResponse
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units,
                LineTotal = i.UnitPrice * i.Units
            }).ToList(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = remaining,
            Refunds = refunds,
            Payment = payment
        };
    }

    private static RefundResponse BuildRefundResponse(Order order, PaymentRefund refund)
    {
        var remaining = order.CapturedAmount > 0 ? Math.Max(0, order.CapturedAmount - order.RefundedAmount) : 0;
        return new RefundResponse
        {
            RefundId = refund.Id,
            PayPalRefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Reason = refund.Reason,
            TotalRefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = remaining,
            PaymentStatus = order.PaymentStatus.ToString(),
            CreatedAt = refund.CreatedAt
        };
    }

    private static PaymentMethodResponse BuildPaymentMethodResponse(PaymentMethod paymentMethod)
    {
        var masked = string.IsNullOrWhiteSpace(paymentMethod.Last4)
            ? "Saved card"
            : $"**** **** **** {paymentMethod.Last4}";
        return new PaymentMethodResponse
        {
            PaymentMethodId = paymentMethod.Id,
            Last4 = paymentMethod.Last4,
            Brand = paymentMethod.Brand,
            Expiry = paymentMethod.Expiry,
            CardholderName = paymentMethod.CardholderName,
            Alias = paymentMethod.Alias,
            MaskedCard = masked,
            CreatedAt = paymentMethod.CreatedAt
        };
    }

    private static Address NormalizeOrderAddress(AddressInput? input)
    {
        if (input == null)
        {
            return new Address("123 Main St.", "Kent", "OH", "United States", "44240");
        }
        var street = FirstNonEmpty(input.Street, input.AddressLine1, "123 Main St.");
        var city = FirstNonEmpty(input.City, input.AdminArea2, "Kent");
        var state = FirstNonEmpty(input.State, input.AdminArea1, "OH");
        var country = FirstNonEmpty(input.Country, input.CountryCode, "United States");
        var zip = FirstNonEmpty(input.ZipCode, input.PostalCode, input.Zip, "44240");
        return new Address(street, city, state, country, zip);
    }

    private static NormalizedCard NormalizeCard(CardInput input)
    {
        var number = (input.Number ?? input.CardNumber ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty).Trim();
        if (number.Length < 13 || number.Length > 19 || !number.All(char.IsDigit))
        {
            throw new PaymentValidationException("A valid card number (13-19 digits) is required.");
        }

        var name = FirstNonEmpty(input.Name, input.CardholderName, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentValidationException("The cardholder name is required.");
        }
        if (name.Length > 300)
        {
            throw new PaymentValidationException("The cardholder name must be 300 characters or fewer.");
        }

        var expiry = NormalizeExpiry(input);
        var securityCode = FirstNonEmpty(input.SecurityCode, input.Cvv, input.Cvc, string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(securityCode) && (securityCode.Length is < 3 or > 4 || !securityCode.All(char.IsDigit)))
        {
            throw new PaymentValidationException("The card security code must be 3 or 4 digits.");
        }

        return new NormalizedCard
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = string.IsNullOrWhiteSpace(securityCode) ? null : securityCode,
            BillingAddress = NormalizeBillingAddress(input.BillingAddress)
        };
    }

    private static string NormalizeExpiry(CardInput input)
    {
        var raw = FirstNonEmpty(input.Expiry, input.Expiration, input.ExpirationDate, string.Empty).Trim();
        int year = 0;
        int month = 0;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var match = Regex.Match(raw, @"^(\d{4})[-/](\d{1,2})$");
            if (match.Success)
            {
                year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                match = Regex.Match(raw, @"^(\d{1,2})[-/](\d{2,4})$");
                if (match.Success)
                {
                    month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    year = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    if (year < 100)
                    {
                        year += 2000;
                    }
                }
            }
        }
        else if ((input.ExpMonth ?? input.ExpirationMonth).HasValue && (input.ExpYear ?? input.ExpirationYear).HasValue)
        {
            month = (input.ExpMonth ?? input.ExpirationMonth)!.Value;
            var rawYear = (input.ExpYear ?? input.ExpirationYear)!.Value;
            year = rawYear < 100 ? rawYear + 2000 : rawYear;
        }

        if (year < 2000 || year > 9999 || month < 1 || month > 12)
        {
            throw new PaymentValidationException("A valid card expiry (YYYY-MM) is required.");
        }
        return $"{year:D4}-{month:D2}";
    }

    private static PayPalBillingAddress NormalizeBillingAddress(BillingAddressInput? input)
    {
        if (input == null)
        {
            return new PayPalBillingAddress
            {
                AddressLine1 = "123 Main St",
                AdminArea2 = "Kent",
                AdminArea1 = "OH",
                PostalCode = "44240",
                CountryCode = "US"
            };
        }
        var country = FirstNonEmpty(input.CountryCode, input.Country, "US").Trim();
        return new PayPalBillingAddress
        {
            AddressLine1 = FirstNonEmpty(input.AddressLine1, input.Street, "123 Main St"),
            AddressLine2 = input.AddressLine2,
            AdminArea2 = FirstNonEmpty(input.AdminArea2, input.City, "Kent"),
            AdminArea1 = FirstNonEmpty(input.AdminArea1, input.State, "OH"),
            PostalCode = FirstNonEmpty(input.PostalCode, input.ZipCode, input.Zip, "44240"),
            CountryCode = NormalizeCountryCode(country)
        };
    }

    private static string NormalizeCountryCode(string country)
    {
        var value = country.Trim();
        if (value.Length == 2)
        {
            return value.ToUpperInvariant();
        }
        var normalized = value.ToLowerInvariant();
        return normalized switch
        {
            "united states" or "usa" or "united states of america" => "US",
            "canada" => "CA",
            "united kingdom" or "uk" or "great britain" => "GB",
            "australia" => "AU",
            "germany" => "DE",
            "france" => "FR",
            _ => "US"
        };
    }

    private static PayPalMoney BuildMoney(decimal amount, string currency)
    {
        return new PayPalMoney
        {
            CurrencyCode = currency,
            Value = FormatAmount(amount)
        };
    }

    private static string FormatAmount(decimal amount)
    {
        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static decimal? ParseMoney(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return string.Empty;
    }

    private string TryGetCurrency()
    {
        try
        {
            return _settings.GetCurrency();
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static string BuildRefundRequestId(string paymentKey, string idempotencyKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
        return $"esw-refund-{paymentKey}-{hash[..32]}";
    }


    private static Dictionary<string, List<Order>> BuildOrderIndex(List<Order> orders)
    {
        var index = new Dictionary<string, List<Order>>(StringComparer.OrdinalIgnoreCase);
        void Add(string? id, Order order)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }
            if (!index.TryGetValue(id!, out var list))
            {
                list = new List<Order>();
                index[id!] = list;
            }
            if (!list.Any(o => o.Id == order.Id))
            {
                list.Add(order);
            }
        }

        foreach (var order in orders)
        {
            Add(order.PayPalOrderId, order);
            Add(order.AuthorizationId, order);
            Add(order.CaptureId, order);
            foreach (var refund in order.Refunds)
            {
                Add(refund.PayPalRefundId, order);
            }
        }
        return index;
    }

    private static Dictionary<string, Order> BuildOrderPrefixIndex(List<Order> orders)
    {
        var index = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            if (string.IsNullOrWhiteSpace(order.PaymentKey) || order.PaymentKey.Length < 8)
            {
                continue;
            }
            index[$"ESW-{order.Id}-{order.PaymentKey[..8]}"] = order;
        }
        return index;
    }

    private static int? MatchOrder(PayPalTransactionInfo? info, Dictionary<string, List<Order>> orderIndex, Dictionary<string, Order> prefixIndex)
    {
        if (info == null)
        {
            return null;
        }

        foreach (var candidate in new[] { info.TransactionId, info.PayPalReferenceId })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && orderIndex.TryGetValue(candidate!, out var matched))
            {
                return matched.First().Id;
            }
        }

        foreach (var candidate in new[] { info.InvoiceId, info.CustomField })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }
            foreach (var prefix in prefixIndex)
            {
                if (candidate.Equals(prefix.Key, StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith(prefix.Key + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return prefix.Value.Id;
                }
            }
        }
        return null;
    }

    private static ReconciliationPaypalTransaction MapPaypalTransaction(PayPalTransactionDetail detail, int? matchedOrderId)
    {
        var info = detail.TransactionInfo;
        return new ReconciliationPaypalTransaction
        {
            TransactionId = info?.TransactionId,
            PaypalReferenceId = info?.PayPalReferenceId,
            PaypalReferenceIdType = info?.PayPalReferenceIdType,
            TransactionEventCode = info?.TransactionEventCode,
            TransactionStatus = info?.TransactionStatus,
            TransactionAmount = ParseMoney(info?.TransactionAmount?.Value),
            Currency = info?.TransactionAmount?.CurrencyCode,
            FeeAmount = ParseMoney(info?.FeeAmount?.Value),
            InvoiceId = info?.InvoiceId,
            CustomField = info?.CustomField,
            TransactionInitiationDate = ParseDate(info?.TransactionInitiationDate),
            InstrumentType = info?.InstrumentType,
            MatchedOrderId = matchedOrderId
        };
    }

    private static ReconciliationEshopOrder MapEshopOrder(Order order, List<PayPalTransactionInfo> matchedTransactions)
    {
        return new ReconciliationEshopOrder
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = order.Currency ?? string.Empty,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            CaptureId = order.CaptureId,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            OrderDate = order.OrderDate,
            PaidAt = order.PaidAt,
            FulfilledAt = order.FulfilledAt,
            MatchedTransactionIds = matchedTransactions.Where(t => !string.IsNullOrWhiteSpace(t.TransactionId)).Select(t => t.TransactionId!).Distinct().ToList()
        };
    }

    private sealed class NormalizedCard
    {
        public string Name { get; set; } = string.Empty;
        public string Number { get; set; } = string.Empty;
        public string Expiry { get; set; } = string.Empty;
        public string? SecurityCode { get; set; }
        public PayPalBillingAddress BillingAddress { get; set; } = new();
    }
}






