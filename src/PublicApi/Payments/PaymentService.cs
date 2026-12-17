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
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService
{
    private readonly CatalogContext _context;
    private readonly PayPalClient _paypal;
    private readonly KeyedLock _keyedLock;

    public PaymentService(CatalogContext context, PayPalClient paypal, KeyedLock keyedLock)
    {
        _context = context;
        _paypal = paypal;
        _keyedLock = keyedLock;
    }

    public async Task<CreateOrderResponse> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "The caller identity is missing.");
        }
        if (request.Items is null || request.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "EMPTY_ORDER", "At least one catalog item is required.");
        }

        var requested = new Dictionary<int, int>();
        foreach (var item in request.Items)
        {
            if (item.CatalogItemId <= 0 || item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_ORDER_ITEM", "catalogItemId and quantity must be positive.");
            }
            requested[item.CatalogItemId] = requested.GetValueOrDefault(item.CatalogItemId) + item.Quantity;
        }

        var catalogIds = requested.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var missing = catalogIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(400, "CATALOG_ITEM_NOT_FOUND",
                $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var catalogItem in catalogItems)
        {
            var quantity = requested[catalogItem.Id];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, quantity));
        }

        var order = new Order(buyerId, BuildShippingAddress(request.ShippingAddress), orderItems);
        var currency = _paypal.Currency;
        order.SetCurrency(currency);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        return new CreateOrderResponse
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Status = order.Status.ToString(),
            Total = RoundMoney(order.Total()),
            Currency = currency,
            Items = MapItems(order)
        };
    }

    public async Task<PaymentStateResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        using var orderLock = await _keyedLock.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        if (order.Payment is not null && order.Payment.Status is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            return BuildPaymentState(order);
        }

        if (order.Status == OrderStatus.Cancelled || order.Payment?.Status == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {orderId} was cancelled and cannot be paid.");
        }

        if (request.PaymentMethodId.HasValue && request.ResolveCard() is not null)
        {
            throw new PaymentOperationException(400, "MULTIPLE_PAYMENT_SOURCES",
                "Provide either paymentMethodId or card details, not both.");
        }
        if (!request.PaymentMethodId.HasValue && request.ResolveCard() is null)
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED",
                "Provide either paymentMethodId or card details.");
        }

        PayPalCardRequest cardRequest;
        if (request.PaymentMethodId.HasValue)
        {
            using var methodLock = await _keyedLock.AcquireAsync($"pm-{request.PaymentMethodId.Value}", cancellationToken);
            var saved = await _context.SavedPaymentMethods
                .FirstOrDefaultAsync(m => m.Id == request.PaymentMethodId.Value && m.BuyerId == buyerId, cancellationToken);
            if (saved is null)
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND",
                    $"Saved payment method {request.PaymentMethodId.Value} was not found.");
            }
            cardRequest = new PayPalCardRequest { VaultId = saved.VaultId };
        }
        else
        {
            cardRequest = BuildPayPalCardRequest(request.ResolveCard()!);
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? _paypal.Currency : order.Currency;
        var total = RoundMoney(order.Total());
        var customId = BuildOrderCustomId(order);
        var paypalRequest = new PayPalCreateOrderRequest
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnitRequest>
            {
                new()
                {
                    ReferenceId = "default",
                    Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatMoney(total) },
                    CustomId = customId,
                    InvoiceId = $"eshop-inv-{order.PaymentReference}",
                    Description = $"eShopOnWeb order {order.Id}"
                }
            },
            PaymentSource = new PayPalPaymentSourceRequest { Card = cardRequest }
        };

        PayPalOrderResponse paypalOrder;
        try
        {
            paypalOrder = await _paypal.CreateOrderAsync(paypalRequest, $"eshop-pay-{order.PaymentReference}", cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.HasIssueContaining("PAYER_ACTION_REQUIRED") || ex.HasIssueContaining("3DS"))
        {
            throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED",
                "PayPal requires shopper approval in a browser for this payment. This integration does not perform a browser approval round-trip.");
        }

        var payerAction = paypalOrder.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
        if (string.Equals(paypalOrder.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) || payerAction)
        {
            throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED",
                "PayPal requires shopper approval in a browser for this payment. This integration does not perform a browser approval round-trip.");
        }

        var authorization = paypalOrder.PurchaseUnits
            .SelectMany(u => u.Payments?.Authorizations ?? new List<PayPalAuthorization>())
            .FirstOrDefault();
        if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_AUTHORIZATION_MISSING",
                $"PayPal did not return an authorization for the order (PayPal order status: {paypalOrder.Status}).");
        }
        if (!string.Equals(authorization.Status, "CREATED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "PAYMENT_NOT_AUTHORIZED",
                $"PayPal authorization {authorization.Id} is in status {authorization.Status}, not CREATED.");
        }

        var payment = new OrderPayment(order.Id, "PayPal", currency, total);
        payment.SetAuthorization(paypalOrder.Id, authorization.Id, authorization.Status, authorization.ExpirationTime, total, currency);
        order.SetPayment(payment);
        order.MarkAuthorized();
        _context.OrderPayments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        return BuildPaymentState(order);
    }

    public async Task<PaymentStateResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await _keyedLock.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }
        if (order.Payment is null || string.IsNullOrWhiteSpace(order.Payment.AuthorizationId))
        {
            throw new PaymentOperationException(409, "PAYMENT_NOT_AUTHORIZED",
                $"Order {orderId} has no authorized payment. Pay the order before fulfilment.");
        }
        if (!string.IsNullOrWhiteSpace(order.Payment.CaptureId))
        {
            return BuildPaymentState(order);
        }
        if (order.Status == OrderStatus.Cancelled || order.Payment.Status == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED",
                $"Order {orderId} was cancelled and cannot be fulfilled.");
        }
        if (order.Payment.Status != OrderPaymentStatus.Authorized)
        {
            throw new PaymentOperationException(409, "PAYMENT_NOT_AUTHORIZED",
                $"Order {orderId} payment is {order.Payment.Status}, not Authorized.");
        }

        var payment = order.Payment;
        var authorization = await RefreshAuthorizationAsync(order, payment, cancellationToken);
        payment.SetAuthorizationStatus(authorization.Status, authorization.ExpirationTime ?? payment.AuthorizationExpiresAt);
        await _context.SaveChangesAsync(cancellationToken);

        if (string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_NOT_USABLE",
                $"Order {orderId}: PayPal authorization {payment.AuthorizationId} is {authorization.Status} and cannot be captured. Operator action: request a new payment from the shopper and place a new order.");
        }
        if (string.Equals(authorization.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_ALREADY_CAPTURED",
                $"Order {orderId}: PayPal authorization {payment.AuthorizationId} is already {authorization.Status} outside eShop. Operator action: reconcile the order before capturing again.");
        }

        var renewalAttempted = false;
        if (IsStale(authorization))
        {
            authorization = await ReauthorizeOrThrowAsync(order, payment, cancellationToken);
            renewalAttempted = true;
        }

        PayPalCapture capture;
        try
        {
            capture = await CaptureAsync(order, payment, cancellationToken);
        }
        catch (PayPalApiException ex) when (!renewalAttempted && IsStaleAuthorizationError(ex))
        {
            authorization = await ReauthorizeOrThrowAsync(order, payment, cancellationToken);
            renewalAttempted = true;
            capture = await CaptureAsync(order, payment, cancellationToken);
        }

        if (capture.SellerReceivableBreakdown?.PayPalFee is null
            || capture.SellerReceivableBreakdown?.NetAmount is null
            || capture.Amount is null)
        {
            capture = await _paypal.GetCaptureAsync(capture.Id, cancellationToken);
        }

        var capturedAmount = ParseMoney(capture.Amount?.Value) ?? payment.Amount;
        var fee = ParseMoney(capture.SellerReceivableBreakdown?.PayPalFee?.Value);
        var net = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value);

        payment.SetAuthorizationStatus("CAPTURED");
        payment.SetCapture(capture.Id, capture.Status, capturedAmount, fee, net);
        order.MarkFulfilled();
        await _context.SaveChangesAsync(cancellationToken);

        return BuildPaymentState(order);
    }

    public async Task<PaymentStateResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await _keyedLock.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }
        if (order.Status == OrderStatus.Cancelled || order.Payment?.Status == OrderPaymentStatus.Cancelled)
        {
            return BuildPaymentState(order);
        }
        if (!string.IsNullOrWhiteSpace(order.Payment?.CaptureId)
            || order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
        {
            throw new PaymentOperationException(409, "ALREADY_FULFILLED",
                $"Order {orderId} has already been fulfilled; use the refunds endpoint to return captured money.");
        }

        if (order.Payment is not null
            && order.Payment.Status == OrderPaymentStatus.Authorized
            && !string.IsNullOrWhiteSpace(order.Payment.AuthorizationId))
        {
            try
            {
                var voidResponse = await _paypal.VoidAuthorizationAsync(
                    order.Payment.AuthorizationId,
                    $"eshop-void-{order.PaymentReference}-{order.Payment.AuthorizationId}",
                    cancellationToken);
                order.Payment.MarkCancelled(voidResponse?.Status ?? "VOIDED");
            }
            catch (PayPalApiException ex) when (ex.StatusCode == 404 || ex.HasIssueContaining("VOIDED"))
            {
                order.Payment.MarkCancelled("VOIDED");
            }
        }
        else
        {
            order.Payment?.MarkCancelled();
        }

        order.MarkCancelled();
        await _context.SaveChangesAsync(cancellationToken);
        return BuildPaymentState(order);
    }

    public async Task<RefundResponse> RefundOrderAsync(string caller, bool isAdmin, int orderId, RefundRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "idempotencyKey is required.");
        }
        var idempotencyKey = request.IdempotencyKey.Trim();
        if (idempotencyKey.Length > 255)
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_TOO_LONG", "idempotencyKey must be 255 characters or fewer.");
        }

        using var orderLock = await _keyedLock.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }
        if (!isAdmin && !string.Equals(order.BuyerId, caller, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }
        if (order.Payment is null || string.IsNullOrWhiteSpace(order.Payment.CaptureId))
        {
            throw new PaymentOperationException(409, "PAYMENT_NOT_CAPTURED",
                $"Order {orderId} has not been fulfilled and captured, so it cannot be refunded.");
        }

        var payment = order.Payment;
        var existing = payment.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing is not null)
        {
            return BuildRefundResponse(order, existing, true);
        }

        var captured = payment.CapturedAmount ?? 0m;
        var refunded = SumRefunded(payment);
        var remaining = RoundMoney(captured - refunded);
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, "ALREADY_FULLY_REFUNDED",
                $"Order {orderId} has already been fully refunded ({FormatMoney(captured)} {payment.Currency}).");
        }

        var amount = request.Amount.HasValue ? RoundMoney(request.Amount.Value) : remaining;
        if (amount <= 0m)
        {
            throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
        }
        if (amount > remaining)
        {
            throw new PaymentOperationException(422, "REFUND_EXCEEDS_CAPTURED",
                $"Refund amount {FormatMoney(amount)} exceeds the remaining refundable amount {FormatMoney(remaining)} {payment.Currency} for order {orderId}.");
        }

        var note = request.Note ?? request.Reason;
        if (!string.IsNullOrEmpty(note) && note.Length > 255)
        {
            note = note.Substring(0, 255);
        }

        var requestId = $"eshop-refund-{order.PaymentReference}-{HashKey(idempotencyKey)}";
        var customId = BuildOrderCustomId(order);
        PayPalRefund paypalRefund;
        try
        {
            paypalRefund = await _paypal.RefundCaptureAsync(payment.CaptureId,
                FormatMoney(amount),
                payment.Currency,
                requestId,
                customId,
                note,
                cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.HasIssueContaining("REFUND_AMOUNT_EXCEEDED"))
        {
            throw new PaymentOperationException(422, "REFUND_EXCEEDS_CAPTURED",
                $"PayPal rejected the refund because it exceeds the remaining captured amount: {ex.Message}");
        }

        var refundedAmount = ParseMoney(paypalRefund.Amount?.Value) ?? amount;
        var refund = new PaymentRefund(payment.Id,
            paypalRefund.Id,
            idempotencyKey,
            refundedAmount,
            payment.Currency,
            paypalRefund.Status ?? "COMPLETED",
            note);
        payment.AddRefund(refund);
        payment.RefreshRefundStatus();
        order.RefreshRefundStatus();
        _context.PaymentRefunds.Add(refund);
        await _context.SaveChangesAsync(cancellationToken);

        return BuildRefundResponse(order, refund, false);
    }

    public async Task<List<PaymentStateResponse>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _context.Orders
            .Include("OrderItems")
            .Include("Payment.Refunds")
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
        return orders.Select(BuildPaymentState).ToList();
    }

    public async Task<SavedPaymentMethodResponse> SavePaymentMethodAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken)
    {
        var card = request.ResolveCard();
        if (card is null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }
        var cardRequest = BuildPayPalCardRequest(card);

        var tokenRequest = new PayPalCreatePaymentTokenRequest
        {
            Customer = new PayPalCustomer { MerchantCustomerId = DeriveMerchantCustomerId(buyerId) },
            PaymentSource = new PayPalPaymentSourceRequest { Card = cardRequest }
        };

        var token = await _paypal.CreatePaymentTokenAsync(tokenRequest, $"eshop-vault-{Guid.NewGuid():N}", cancellationToken);
        if (string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_VAULT_FAILED", "PayPal did not return a saved payment token id.");
        }

        var cardResponse = token.PaymentSource?.Card;
        var lastDigits = cardResponse?.LastDigits;
        if (string.IsNullOrWhiteSpace(lastDigits))
        {
            lastDigits = cardRequest.Number![^4..];
        }

        var saved = new SavedPaymentMethod(
            buyerId,
            "PayPal",
            token.Id,
            token.Customer?.Id,
            cardRequest.Name!,
            string.IsNullOrWhiteSpace(cardResponse?.Brand) ? "UNKNOWN" : cardResponse!.Brand!,
            lastDigits,
            string.IsNullOrWhiteSpace(cardResponse?.Expiry) ? cardRequest.Expiry! : cardResponse!.Expiry!,
            cardResponse?.Type);

        _context.SavedPaymentMethods.Add(saved);
        await _context.SaveChangesAsync(cancellationToken);
        return MapSavedPaymentMethod(saved);
    }

    public async Task<List<SavedPaymentMethodResponse>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _context.SavedPaymentMethods
            .Where(m => m.BuyerId == buyerId)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);
        return methods.Select(MapSavedPaymentMethod).ToList();
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        using var methodLock = await _keyedLock.AcquireAsync($"pm-{paymentMethodId}", cancellationToken);
        var saved = await _context.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);
        if (saved is null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND",
                $"Saved payment method {paymentMethodId} was not found.");
        }

        try
        {
            await _paypal.DeletePaymentTokenAsync(saved.VaultId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
            // The token is already gone at PayPal; removing it locally is still correct.
        }

        _context.SavedPaymentMethods.Remove(saved);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationResponse> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (from >= to)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "'from' must be earlier than 'to'.");
        }

        var transactions = await FetchAllTransactionsAsync(from, to, cancellationToken);
        var orders = await _context.Orders
            .Include("OrderItems")
            .Include("Payment.Refunds")
            .OrderBy(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var providerIdToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var orderByReference = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            if (!string.IsNullOrWhiteSpace(order.PaymentReference))
            {
                orderByReference[order.PaymentReference] = order.Id;
            }
            var payment = order.Payment;
            if (payment is null)
            {
                continue;
            }
            AddProviderId(providerIdToOrder, payment.PayPalOrderId, order.Id);
            AddProviderId(providerIdToOrder, payment.AuthorizationId, order.Id);
            AddProviderId(providerIdToOrder, payment.CaptureId, order.Id);
            foreach (var refund in payment.Refunds)
            {
                AddProviderId(providerIdToOrder, refund.PayPalRefundId, order.Id);
            }
        }

        var matchedTransactionsByOrder = new Dictionary<int, List<string>>();
        var reconciliationTransactions = new List<ReconciliationTransaction>();
        foreach (var tx in transactions)
        {
            var orderId = ResolveOrderId(tx, ordersById, providerIdToOrder, orderByReference);
            var matched = orderId.HasValue && ordersById.ContainsKey(orderId.Value);
            var item = MapReconciliationTransaction(tx, orderId, matched);
            reconciliationTransactions.Add(item);
            if (matched)
            {
                if (!matchedTransactionsByOrder.TryGetValue(orderId!.Value, out var list))
                {
                    list = new List<string>();
                    matchedTransactionsByOrder[orderId.Value] = list;
                }
                var key = tx.TransactionId ?? $"{tx.TransactionEventCode}:{tx.TransactionInitiationDate:O}";
                if (!list.Contains(key))
                {
                    list.Add(key);
                }
            }
        }

        var eshopOrders = new List<ReconciliationOrder>();
        var unmatchedEshopOrders = new List<ReconciliationOrder>();
        foreach (var order in orders.Where(o => o.OrderDate >= from && o.OrderDate <= to))
        {
            var matchedTxIds = matchedTransactionsByOrder.GetValueOrDefault(order.Id) ?? new List<string>();
            var matched = matchedTxIds.Count > 0;
            var entry = MapReconciliationOrder(order, matched, matchedTxIds);
            eshopOrders.Add(entry);
            if (!matched)
            {
                unmatchedEshopOrders.Add(entry);
            }
        }

        var unmatchedPaypal = reconciliationTransactions.Where(t => !t.Matched).ToList();
        return new ReconciliationResponse
        {
            From = from,
            To = to,
            Summary = new ReconciliationSummary
            {
                PaypalTransactionCount = reconciliationTransactions.Count,
                MatchedTransactionCount = reconciliationTransactions.Count(t => t.Matched),
                UnmatchedPaypalTransactionCount = unmatchedPaypal.Count,
                EshopOrderCount = eshopOrders.Count,
                MatchedEshopOrderCount = eshopOrders.Count(o => o.Matched),
                UnmatchedEshopOrderCount = unmatchedEshopOrders.Count
            },
            Transactions = reconciliationTransactions,
            UnmatchedPayPalTransactions = unmatchedPaypal,
            EshopOrders = eshopOrders,
            UnmatchedEshopOrders = unmatchedEshopOrders
        };
    }

    private async Task<List<PayPalTransactionInfo>> FetchAllTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var result = new List<PayPalTransactionInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = from;
        const int windowDays = 30;
        const int pageSize = 500;

        while (cursor < to)
        {
            var windowEnd = cursor.AddDays(windowDays);
            if (windowEnd > to)
            {
                windowEnd = to;
            }

            var page = 1;
            while (true)
            {
                var response = await _paypal.SearchTransactionsAsync(cursor, windowEnd, page, pageSize, cancellationToken);
                var details = response.TransactionDetails ?? new List<PayPalTransactionDetail>();
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }
                    var dedupeKey = $"{info.TransactionId}|{info.TransactionEventCode}|{info.TransactionInitiationDate:O}|{info.TransactionAmount?.Value}|{info.TransactionStatus}";
                    if (seen.Add(dedupeKey))
                    {
                        result.Add(info);
                    }
                }

                if (details.Count == 0)
                {
                    break;
                }
                if (response.TotalPages > 0 && page >= response.TotalPages)
                {
                    break;
                }
                if (response.TotalPages <= 0 && details.Count < pageSize)
                {
                    break;
                }
                page++;
            }

            if (windowEnd >= to)
            {
                break;
            }
            cursor = windowEnd;
        }

        return result;
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include("OrderItems")
            .Include("Payment.Refunds")
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<PayPalAuthorization> RefreshAuthorizationAsync(Order order, OrderPayment payment, CancellationToken cancellationToken)
    {
        try
        {
            return await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_NOT_FOUND",
                $"Order {order.Id}: PayPal authorization {payment.AuthorizationId} was not found. Operator action: request a new payment from the shopper and place a new order.");
        }
    }

    private async Task<PayPalAuthorization> ReauthorizeOrThrowAsync(Order order, OrderPayment payment, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _paypal.ReauthorizeAsync(
                payment.AuthorizationId!,
                FormatMoney(payment.Amount),
                payment.Currency,
                $"eshop-reauth-{order.PaymentReference}-{payment.AuthorizationId}",
                cancellationToken);
            var newId = string.IsNullOrWhiteSpace(response.Id) ? payment.AuthorizationId! : response.Id;
            var renewedStatus = string.IsNullOrWhiteSpace(response.Status) ? "CREATED" : response.Status;
            payment.UpdateAuthorization(newId, renewedStatus, response.ExpirationTime ?? payment.AuthorizationExpiresAt);
            await _context.SaveChangesAsync(cancellationToken);

            if (string.Equals(renewedStatus, "VOIDED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(renewedStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(409, "AUTHORIZATION_RENEWAL_FAILED",
                    $"Order {order.Id}: the renewed PayPal authorization {newId} is {renewedStatus}. Operator action: request a new payment from the shopper and place a new order.");
            }
            return response;
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_RENEWAL_FAILED",
                $"Order {order.Id}: PayPal authorization {payment.AuthorizationId} is stale and could not be renewed ({ex.Message}). Operator action: ask the shopper to authorize a new payment for a new order, or cancel this order; do not fulfil until a valid authorization exists.");
        }
    }

    private async Task<PayPalCapture> CaptureAsync(Order order, OrderPayment payment, CancellationToken cancellationToken)
    {
        return await _paypal.CaptureAuthorizationAsync(
            payment.AuthorizationId!,
            FormatMoney(payment.Amount),
            payment.Currency,
            $"eshop-capture-{order.PaymentReference}-{payment.AuthorizationId}",
            cancellationToken);
    }

    private static bool IsStale(PayPalAuthorization authorization)
    {
        return authorization.ExpirationTime.HasValue
            && authorization.ExpirationTime.Value <= DateTimeOffset.UtcNow.AddSeconds(60);
    }

    private static bool IsStaleAuthorizationError(PayPalApiException ex)
    {
        return ex.HasIssueContaining("EXPIRED")
            || ex.HasIssueContaining("REAUTHORIZE")
            || ex.HasIssueContaining("HONOR");
    }

    private static PaymentStateResponse BuildPaymentState(Order order)
    {
        var payment = order.Payment;
        var refunded = payment is null ? 0m : SumRefunded(payment);
        var captured = payment?.CapturedAmount;
        var remaining = captured.HasValue ? RoundMoney(Math.Max(0m, captured.Value - refunded)) : 0m;

        var refundDtos = payment?.Refunds
            .OrderBy(r => r.CreatedAt)
            .Select(MapRefundDetails)
            .ToList() ?? new List<RefundDetailsResponse>();

        PaymentDetailsResponse? paymentDetails = null;
        if (payment is not null)
        {
            paymentDetails = new PaymentDetailsResponse
            {
                Provider = payment.Provider,
                Status = payment.Status.ToString(),
                Currency = payment.Currency,
                Amount = RoundMoney(payment.Amount),
                PayPalOrderId = payment.PayPalOrderId,
                AuthorizationId = payment.AuthorizationId,
                AuthorizationStatus = payment.AuthorizationStatus,
                AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
                CaptureId = payment.CaptureId,
                CaptureStatus = payment.CaptureStatus,
                CapturedAmount = payment.CapturedAmount,
                PayPalFee = payment.PayPalFee,
                NetAmount = payment.NetAmount,
                RefundedAmount = RoundMoney(refunded),
                RemainingRefundable = remaining,
                Refunds = refundDtos
            };
        }

        return new PaymentStateResponse
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Status = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString() ?? OrderPaymentStatus.AwaitingPayment.ToString(),
            Total = RoundMoney(order.Total()),
            Currency = string.IsNullOrWhiteSpace(order.Currency) ? payment?.Currency ?? string.Empty : order.Currency,
            Items = MapItems(order),
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = RoundMoney(refunded),
            RemainingRefundable = remaining,
            Refunds = refundDtos,
            Payment = paymentDetails
        };
    }

    private static RefundResponse BuildRefundResponse(Order order, PaymentRefund refund, bool idempotentReplay)
    {
        var payment = order.Payment!;
        var totalRefunded = RoundMoney(SumRefunded(payment));
        var captured = payment.CapturedAmount ?? 0m;
        return new RefundResponse
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            Note = refund.Note,
            IdempotencyKey = refund.IdempotencyKey,
            TotalRefunded = totalRefunded,
            RemainingRefundable = RoundMoney(Math.Max(0m, captured - totalRefunded)),
            CreatedAt = refund.CreatedAt,
            IdempotentReplay = idempotentReplay
        };
    }

    private static RefundDetailsResponse MapRefundDetails(PaymentRefund refund)
    {
        return new RefundDetailsResponse
        {
            RefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            Note = refund.Note,
            IdempotencyKey = refund.IdempotencyKey,
            CreatedAt = refund.CreatedAt
        };
    }

    private static SavedPaymentMethodResponse MapSavedPaymentMethod(SavedPaymentMethod method)
    {
        return new SavedPaymentMethodResponse
        {
            PaymentMethodId = method.Id,
            Provider = method.Provider,
            Brand = method.Brand,
            LastDigits = method.LastDigits,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CardType = method.CardType,
            CreatedAt = method.CreatedAt
        };
    }

    private static List<OrderItemResponse> MapItems(Order order)
    {
        return order.OrderItems.Select(i => new OrderItemResponse
        {
            CatalogItemId = i.ItemOrdered.CatalogItemId,
            ProductName = i.ItemOrdered.ProductName,
            UnitPrice = i.UnitPrice,
            Quantity = i.Units,
            LineTotal = RoundMoney(i.UnitPrice * i.Units)
        }).ToList();
    }

    private static Address BuildShippingAddress(AddressRequest? request)
    {
        return new Address(
            string.IsNullOrWhiteSpace(request?.Street) ? "123 Main St." : request!.Street!,
            string.IsNullOrWhiteSpace(request?.City) ? "Kent" : request!.City!,
            string.IsNullOrWhiteSpace(request?.State) ? "OH" : request!.State!,
            string.IsNullOrWhiteSpace(request?.Country) ? "United States" : request!.Country!,
            string.IsNullOrWhiteSpace(request?.ZipCode) ? "44240" : request!.ZipCode!);
    }

    private static PayPalBillingAddress BuildBillingAddress(BillingAddressRequest? request)
    {
        return new PayPalBillingAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(request?.AddressLine1) ? "123 Main St" : request!.AddressLine1,
            AddressLine2 = request?.AddressLine2,
            AdminArea1 = string.IsNullOrWhiteSpace(request?.AdminArea1) ? "CA" : request!.AdminArea1,
            AdminArea2 = string.IsNullOrWhiteSpace(request?.AdminArea2) ? "San Jose" : request!.AdminArea2,
            PostalCode = string.IsNullOrWhiteSpace(request?.PostalCode) ? "95131" : request!.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(request?.CountryCode) ? "US" : request!.CountryCode!.Trim().ToUpperInvariant()
        };
    }

    private static PayPalCardRequest BuildPayPalCardRequest(CardDetailsRequest card)
    {
        if (string.IsNullOrWhiteSpace(card.Name))
        {
            throw new PaymentOperationException(400, "INVALID_CARD", "Card holder name is required.");
        }
        var number = NormalizeCardNumber(card.Number);
        var expiry = NormalizeExpiry(card.Expiry);
        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (!Regex.IsMatch(securityCode, @"^[0-9]{3,4}$"))
        {
            throw new PaymentOperationException(400, "INVALID_CARD", "A 3- or 4-digit security code is required.");
        }

        return new PayPalCardRequest
        {
            Name = card.Name.Trim(),
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = BuildBillingAddress(card.BillingAddress)
        };
    }

    private static string NormalizeCardNumber(string? number)
    {
        var digits = new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (!Regex.IsMatch(digits, @"^[0-9]{13,19}$"))
        {
            throw new PaymentOperationException(400, "INVALID_CARD", "Card number must contain 13 to 19 digits.");
        }
        return digits;
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        if (Regex.IsMatch(value, @"^[0-9]{4}-(0[1-9]|1[0-2])$"))
        {
            return value;
        }
        var monthYear4 = Regex.Match(value, @"^(0[1-9]|1[0-2])/([0-9]{4})$");
        if (monthYear4.Success)
        {
            return $"{monthYear4.Groups[2].Value}-{monthYear4.Groups[1].Value}";
        }
        var monthYear2 = Regex.Match(value, @"^(0[1-9]|1[0-2])/([0-9]{2})$");
        if (monthYear2.Success)
        {
            return $"20{monthYear2.Groups[2].Value}-{monthYear2.Groups[1].Value}";
        }
        throw new PaymentOperationException(400, "INVALID_CARD", "Card expiry must be in YYYY-MM format (for example 2030-12).");
    }

    private static string DeriveMerchantCustomerId(string buyerId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(buyerId));
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return "eshop-" + hex[..32];
    }

    private static string HashKey(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..32];
    }

    private static string BuildOrderCustomId(Order order)
    {
        return $"eshop-order-{order.Id}-{order.PaymentReference}";
    }

    private static decimal SumRefunded(OrderPayment payment)
    {
        var sum = 0m;
        foreach (var refund in payment.Refunds)
        {
            if (!string.Equals(refund.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(refund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                sum += refund.Amount;
            }
        }
        return RoundMoney(sum);
    }

    private static decimal RoundMoney(decimal value)
    {
        return decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    private static string FormatMoney(decimal value)
    {
        return RoundMoney(value).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static decimal? ParseMoney(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return RoundMoney(parsed);
        }
        return null;
    }

    private static void AddProviderId(Dictionary<string, int> map, string? id, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            map[id] = orderId;
        }
    }

    private static int? ResolveOrderId(PayPalTransactionInfo tx,
        Dictionary<int, Order> ordersById,
        Dictionary<string, int> providerIdToOrder,
        Dictionary<string, int> orderByReference)
    {
        foreach (var key in new[] { tx.TransactionId, tx.PayPalReferenceId })
        {
            if (!string.IsNullOrWhiteSpace(key) && providerIdToOrder.TryGetValue(key, out var id) && ordersById.ContainsKey(id))
            {
                return id;
            }
        }

        foreach (var field in new[] { tx.CustomField, tx.InvoiceId })
        {
            if (string.IsNullOrWhiteSpace(field))
            {
                continue;
            }
            var trimmed = field.Trim();
            if (orderByReference.TryGetValue(trimmed, out var refOrderId))
            {
                return refOrderId;
            }

            var orderMatch = Regex.Match(trimmed, @"^eshop-order-(\d+)(?:-([0-9a-fA-F]{32}))?$", RegexOptions.IgnoreCase);
            if (orderMatch.Success && int.TryParse(orderMatch.Groups[1].Value, out var parsedId)
                && ordersById.TryGetValue(parsedId, out var order))
            {
                if (orderMatch.Groups[2].Success)
                {
                    if (string.Equals(order.PaymentReference, orderMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase))
                    {
                        return parsedId;
                    }
                }
                else if (string.IsNullOrEmpty(order.PaymentReference))
                {
                    return parsedId;
                }
            }

            foreach (var candidate in ordersById.Values)
            {
                if (!string.IsNullOrWhiteSpace(candidate.PaymentReference)
                    && trimmed.Contains(candidate.PaymentReference, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate.Id;
                }
            }
        }

        return null;
    }

    private static ReconciliationTransaction MapReconciliationTransaction(PayPalTransactionInfo tx, int? orderId, bool matched)
    {
        return new ReconciliationTransaction
        {
            TransactionId = tx.TransactionId,
            PayPalReferenceId = tx.PayPalReferenceId,
            PayPalReferenceIdType = tx.PayPalReferenceIdType,
            EventCode = tx.TransactionEventCode,
            Status = tx.TransactionStatus,
            InitiationDate = tx.TransactionInitiationDate,
            UpdatedDate = tx.TransactionUpdatedDate,
            Amount = ParseMoney(tx.TransactionAmount?.Value),
            Currency = tx.TransactionAmount?.CurrencyCode,
            Fee = ParseMoney(tx.FeeAmount?.Value),
            FeeCurrency = tx.FeeAmount?.CurrencyCode,
            CustomId = tx.CustomField,
            InvoiceId = tx.InvoiceId,
            InstrumentType = tx.InstrumentType,
            InstrumentSubType = tx.InstrumentSubType,
            Subject = tx.TransactionSubject,
            Note = tx.TransactionNote,
            OrderId = orderId,
            Matched = matched
        };
    }

    private static ReconciliationOrder MapReconciliationOrder(Order order, bool matched, List<string> matchedTransactionIds)
    {
        var payment = order.Payment;
        return new ReconciliationOrder
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Status = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString() ?? OrderPaymentStatus.AwaitingPayment.ToString(),
            Total = RoundMoney(order.Total()),
            Currency = string.IsNullOrWhiteSpace(order.Currency) ? payment?.Currency ?? string.Empty : order.Currency,
            AuthorizationId = payment?.AuthorizationId,
            CaptureId = payment?.CaptureId,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment is null ? 0m : SumRefunded(payment),
            Matched = matched,
            MatchedTransactionIds = matchedTransactionIds
        };
    }
}
