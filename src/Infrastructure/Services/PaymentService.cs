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
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class PaymentService : IPaymentService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalSettings _settings;
    private readonly IUriComposer _uriComposer;
    private readonly KeyedAsyncLock _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptions<PayPalSettings> settings,
        IUriComposer uriComposer,
        KeyedAsyncLock locks,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _settings = settings.Value;
        _uriComposer = uriComposer;
        _locks = locks;
        _logger = logger;
    }

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderItemRequestData> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        if (items == null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "ORDER_ITEMS_REQUIRED", "At least one catalog item is required to place an order.");
        }

        var groupedItems = new Dictionary<int, int>();
        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_CATALOG_ITEM", "Each catalog item id must be a positive integer.");
            }
            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_QUANTITY", "Each item quantity must be greater than zero.");
            }

            groupedItems[item.CatalogItemId] = groupedItems.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var catalogIds = groupedItems.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missingIds = catalogIds.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentOperationException(
                400,
                "CATALOG_ITEM_NOT_FOUND",
                $"Catalog item(s) not found: {string.Join(", ", missingIds)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var catalogItem in catalogItems)
        {
            var quantity = groupedItems[catalogItem.Id];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            if (string.IsNullOrWhiteSpace(pictureUri))
            {
                pictureUri = "eCatalog-item-default.png";
            }

            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, quantity));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        await _context.Orders.AddAsync(order, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        var payment = order.InitializePayment(RequireCurrency());
        _context.OrderPayments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        return order;
    }

    public async Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        CardDetails? card,
        int? paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatuses.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {orderId} has been cancelled and cannot be paid.");
        }

        var payment = order.Payment;
        if (payment != null &&
            (!string.IsNullOrWhiteSpace(payment.AuthorizationId)
             || !string.IsNullOrWhiteSpace(payment.CaptureId)
             || payment.Status != PaymentStatuses.Unpaid))
        {
            return order;
        }

        if (order.Status != OrderStatuses.AwaitingPayment)
        {
            throw new PaymentOperationException(409, "ORDER_NOT_AWAITING_PAYMENT", $"Order {orderId} is not awaiting payment (current status: {order.Status}).");
        }

        if (paymentMethodId.HasValue && card != null)
        {
            throw new PaymentOperationException(400, "AMBIGUOUS_PAYMENT_SOURCE", "Provide either card details or a saved paymentMethodId, not both.");
        }
        if (!paymentMethodId.HasValue && card == null)
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide card details or a saved paymentMethodId.");
        }

        string? vaultId = null;
        int? usedPaymentMethodId = null;
        CardDetails? normalizedCard = null;

        if (paymentMethodId.HasValue)
        {
            var paymentMethod = await _context.PaymentMethods
                .FirstOrDefaultAsync(
                    m => m.Id == paymentMethodId.Value && m.BuyerId == buyerId && m.DeletedAt == null,
                    cancellationToken);
            if (paymentMethod == null || string.IsNullOrWhiteSpace(paymentMethod.CardId))
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "The saved payment method was not found or has been removed.");
            }

            vaultId = paymentMethod.CardId;
            usedPaymentMethodId = paymentMethod.Id;
        }
        else
        {
            normalizedCard = CardNormalizer.NormalizeAndValidate(card, buyerId);
        }

        var currency = !string.IsNullOrWhiteSpace(payment?.Currency) ? payment!.Currency : RequireCurrency();
        if (payment == null)
        {
            payment = order.InitializePayment(currency);
            _context.OrderPayments.Add(payment);
        }

        var amount = CardNormalizer.RoundMoney(order.Total());

        if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            PayPalOrderResult payPalOrder;
            var invoiceId = $"ESW-{order.Id}-{Guid.NewGuid():N}";
            try
            {
                payPalOrder = await _payPalClient.CreateOrderAsync(
                    $"order-{order.Id}",
                    amount,
                    currency,
                    $"eshop-order-{order.Id}",
                    invoiceId,
                    $"eshop-pay-{order.Id}-create-{Guid.NewGuid():N}",
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalError(ex, "order creation");
            }

            if (string.IsNullOrWhiteSpace(payPalOrder.OrderId))
            {
                throw new PaymentOperationException(502, "PAYPAL_ORDER_MISSING", "PayPal did not return an order id.");
            }

            payment.SetPayPalOrderId(payPalOrder.OrderId);
            await _context.SaveChangesAsync(cancellationToken);
        }

        var payPalOrderId = payment.PayPalOrderId!;

        PayPalAuthorizationResult authorization;
        try
        {
            authorization = await _payPalClient.AuthorizeOrderAsync(
                payPalOrderId,
                normalizedCard,
                vaultId,
                $"eshop-authorize-{payPalOrderId}",
                cancellationToken);
        }
        catch (PayPalApprovalRequiredException ex)
        {
            payment.ClearPayPalOrderId();
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(409, "PAYER_APPROVAL_REQUIRED", ex.Message, ex);
        }
        catch (PayPalApiException ex)
        {
            if (ex.StatusCode is >= 400 and < 500)
            {
                payment.ClearPayPalOrderId();
                await _context.SaveChangesAsync(cancellationToken);
            }
            throw MapPayPalError(ex, "authorization");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(402, "AUTHORIZATION_DENIED", "PayPal denied the authorization for this card.");
        }

        var now = DateTimeOffset.UtcNow;
        payment.SetAuthorization(
            payPalOrderId,
            authorization.AuthorizationId,
            string.IsNullOrWhiteSpace(authorization.Status) ? "CREATED" : authorization.Status,
            amount,
            authorization.CreatedAt ?? now,
            authorization.ExpiresAt,
            usedPaymentMethodId);
        order.MarkAuthorized();

        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<Order> FulfillOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);

        if (order.Status is OrderStatuses.Fulfilled or OrderStatuses.PartiallyRefunded or OrderStatuses.Refunded)
        {
            return order;
        }

        if (order.Status == OrderStatuses.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        if (order.Payment == null || string.IsNullOrWhiteSpace(order.Payment.AuthorizationId))
        {
            throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED", $"Order {orderId} has no authorized payment. Pay the order before fulfilling it.");
        }

        var payment = order.Payment;
        if (!string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            return order;
        }

        var amount = CardNormalizer.RoundMoney(payment.Amount);
        var currency = !string.IsNullOrWhiteSpace(payment.Currency) ? payment.Currency : RequireCurrency();
        var now = DateTimeOffset.UtcNow;
        var reauthorized = false;

        if (string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(payment.AuthorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw BuildNotRenewableException(order, null, $"Authorization status is {payment.AuthorizationStatus}.");
        }

        if (IsAuthorizationStale(payment, now))
        {
            await ReauthorizeAsync(order, amount, currency, now, cancellationToken);
            reauthorized = true;
        }

        PayPalCaptureResult capture;
        try
        {
            capture = await _payPalClient.CaptureAuthorizationAsync(
                payment.AuthorizationId!,
                amount,
                currency,
                $"eshop-fulfil-{order.Id}-capture-{payment.AuthorizationId}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (!reauthorized && IsAuthorizationExpiredError(ex))
        {
            try
            {
                await ReauthorizeAsync(order, amount, currency, now, cancellationToken);
                reauthorized = true;
                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(
                        payment.AuthorizationId!,
                        amount,
                        currency,
                        $"eshop-fulfil-{order.Id}-capture-{payment.AuthorizationId}-retry",
                        cancellationToken);
                }
                catch (PayPalApiException captureException)
                {
                    throw BuildNotRenewableException(order, captureException, captureException.Message);
                }
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (PayPalApiException reauthorizeException)
            {
                throw BuildNotRenewableException(order, reauthorizeException, reauthorizeException.Message);
            }
            catch (PayPalApprovalRequiredException approvalException)
            {
                throw new PaymentOperationException(409, "PAYER_APPROVAL_REQUIRED", approvalException.Message, approvalException);
            }
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalError(ex, "capture");
        }

        if (string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(402, "CAPTURE_FAILED", $"PayPal could not capture the payment (status: {capture.Status}).");
        }

        payment.SetCapture(
            capture.CaptureId,
            string.IsNullOrWhiteSpace(capture.Status) ? "COMPLETED" : capture.Status,
            capture.Amount > 0 ? capture.Amount : amount,
            capture.Fee,
            capture.NetAmount,
            capture.CapturedAt ?? DateTimeOffset.UtcNow);
        order.MarkFulfilled();

        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);

        if (order.Status == OrderStatuses.Cancelled)
        {
            return order;
        }

        if (order.Status is OrderStatuses.Fulfilled or OrderStatuses.PartiallyRefunded or OrderStatuses.Refunded
            || !string.IsNullOrWhiteSpace(order.Payment?.CaptureId))
        {
            throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", $"Order {orderId} has already been fulfilled and cannot be cancelled. Use the refunds endpoint instead.");
        }

        var payment = order.Payment;
        if (payment == null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }

        if (!string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var result = await _payPalClient.VoidAuthorizationAsync(
                    payment.AuthorizationId,
                    $"eshop-cancel-{order.Id}-void",
                    cancellationToken);
                payment.MarkVoided(string.IsNullOrWhiteSpace(result.Status) ? "VOIDED" : result.Status);
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
            {
                payment.MarkVoided("VOIDED");
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalError(ex, "void");
            }
        }

        order.MarkCancelled();
        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<(Order Order, PaymentRefund Refund)> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "An idempotencyKey is required to refund an order.");
        }

        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 200)
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_TOO_LONG", "idempotencyKey must be 200 characters or fewer.");
        }

        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        var payment = order.Payment;
        if (payment == null || string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            throw new PaymentOperationException(409, "ORDER_NOT_FULFILLED", $"Order {orderId} has not been fulfilled and captured, so it cannot be refunded.");
        }

        var existingRefund = payment.FindRefundByIdempotencyKey(idempotencyKey);
        if (existingRefund != null)
        {
            return (order, existingRefund);
        }

        var capturedAmount = CardNormalizer.RoundMoney(payment.CapturedAmount ?? 0m);
        var alreadyRefunded = CardNormalizer.RoundMoney(payment.RefundedAmount());
        var remaining = CardNormalizer.RoundMoney(capturedAmount - alreadyRefunded);
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, "ORDER_FULLY_REFUNDED", $"Order {orderId} has already been fully refunded.");
        }

        var refundAmount = amount.HasValue
            ? CardNormalizer.RoundMoney(amount.Value)
            : remaining;

        if (refundAmount <= 0m)
        {
            throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
        }

        if (refundAmount > remaining)
        {
            throw new PaymentOperationException(
                409,
                "REFUND_EXCEEDS_CAPTURED",
                $"Refund amount {CardNormalizer.FormatAmount(refundAmount)} exceeds the remaining refundable amount {CardNormalizer.FormatAmount(remaining)} (captured {CardNormalizer.FormatAmount(capturedAmount)}, already refunded {CardNormalizer.FormatAmount(alreadyRefunded)}).");
        }

        var currency = !string.IsNullOrWhiteSpace(payment.Currency) ? payment.Currency : RequireCurrency();
        var keyHash = ComputeSha256Hex(idempotencyKey);
        var requestId = $"eshop-refund-{order.Id}-{keyHash[..32]}";

        PayPalRefundResult refundResult;
        try
        {
            refundResult = await _payPalClient.RefundCaptureAsync(
                payment.CaptureId,
                refundAmount,
                currency,
                reason,
                requestId,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalError(ex, "refund");
        }

        var status = string.IsNullOrWhiteSpace(refundResult.Status) ? "COMPLETED" : refundResult.Status;
        if (string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(502, "REFUND_FAILED", $"PayPal could not process the refund (status: {status}).");
        }

        var actualAmount = refundResult.Amount > 0m ? CardNormalizer.RoundMoney(refundResult.Amount) : refundAmount;
        var refundCurrency = !string.IsNullOrWhiteSpace(refundResult.Currency) ? refundResult.Currency : currency;

        var refund = payment.AddRefund(
            refundResult.RefundId,
            actualAmount,
            refundCurrency,
            status,
            idempotencyKey,
            reason,
            DateTimeOffset.UtcNow);
        _context.PaymentRefunds.Add(refund);

        var totalRefunded = CardNormalizer.RoundMoney(payment.RefundedAmount());
        if (totalRefunded >= capturedAmount)
        {
            payment.MarkRefunded();
            order.MarkRefunded();
        }
        else
        {
            payment.MarkPartiallyRefunded();
            order.MarkPartiallyRefunded();
        }

        await _context.SaveChangesAsync(cancellationToken);
        return (order, refund);
    }

    public async Task<List<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        return await _context.Orders
            .AsNoTracking()
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string buyerId,
        CardDetails card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        var normalizedCard = CardNormalizer.NormalizeAndValidate(card, buyerId);
        var merchantCustomerId = BuildMerchantCustomerId(buyerId);

        PayPalVaultedCard vaulted;
        try
        {
            vaulted = await _payPalClient.SaveCardAsync(merchantCustomerId, normalizedCard, cancellationToken);
        }
        catch (PayPalApprovalRequiredException ex)
        {
            throw new PaymentOperationException(409, "PAYER_APPROVAL_REQUIRED", ex.Message, ex);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalError(ex, "card vaulting");
        }

        var paymentMethod = new PaymentMethod(
            buyerId,
            vaulted.PaymentTokenId,
            vaulted.Brand,
            vaulted.Last4,
            vaulted.Expiry,
            vaulted.CardholderName);

        _context.PaymentMethods.Add(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
        return paymentMethod;
    }

    public async Task<List<PaymentMethod>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        return await _context.PaymentMethods
            .AsNoTracking()
            .Where(m => m.BuyerId == buyerId && m.DeletedAt == null)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(
                m => m.Id == paymentMethodId && m.BuyerId == buyerId && m.DeletedAt == null,
                cancellationToken);
        if (paymentMethod == null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "The saved payment method was not found.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPalClient.DeletePaymentTokenAsync(paymentMethod.CardId, cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.StatusCode == 404)
            {
                _logger.LogInformation("PayPal payment token for saved payment method {PaymentMethodId} was already removed.", paymentMethodId);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalError(ex, "delete payment method");
            }
        }

        paymentMethod.MarkDeleted();
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "'from' must be earlier than 'to'.");
        }

        List<PayPalTransaction> transactions;
        try
        {
            transactions = await _payPalClient.SearchTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalError(ex, "transaction search");
        }

        var allOrders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .ToListAsync(cancellationToken);

        var relevantOrders = allOrders
            .Where(o => IsOrderRelevantToRange(o, from, to))
            .OrderBy(o => o.OrderDate)
            .ToList();

        var idLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in relevantOrders)
        {
            idLookup[$"ESW-{order.Id}"] = order.Id;
            idLookup[$"eshop-order-{order.Id}"] = order.Id;
            if (order.Payment != null)
            {
                AddLookup(idLookup, order.Payment.PayPalOrderId, order.Id);
                AddLookup(idLookup, order.Payment.AuthorizationId, order.Id);
                AddLookup(idLookup, order.Payment.CaptureId, order.Id);
                foreach (var refund in order.Payment.Refunds)
                {
                    AddLookup(idLookup, refund.PayPalRefundId, order.Id);
                }
            }
        }

        var report = new ReconciliationReport
        {
            From = from,
            To = to,
            GeneratedAt = DateTimeOffset.UtcNow
        };

        var matchedTransactionsByOrder = new Dictionary<int, List<string>>();

        foreach (var transaction in transactions)
        {
            var matchedOrderId = FindMatchingOrderId(transaction, idLookup);
            var reportTransaction = new ReconciliationTransaction
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                PayPalReferenceIdType = transaction.PayPalReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                FeeAmount = transaction.FeeAmount,
                NetAmount = transaction.NetAmount,
                InitiationDate = transaction.InitiationDate,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                InstrumentType = transaction.InstrumentType,
                Note = transaction.Note,
                MatchedOrderId = matchedOrderId,
                Matched = matchedOrderId.HasValue
            };
            report.Transactions.Add(reportTransaction);

            if (matchedOrderId.HasValue)
            {
                if (!matchedTransactionsByOrder.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedTransactionsByOrder[matchedOrderId.Value] = list;
                }
                list.Add(transaction.TransactionId);
            }
            else
            {
                report.UnmatchedPayPalTransactions.Add(reportTransaction);
            }
        }

        foreach (var order in relevantOrders)
        {
            var matchedIds = matchedTransactionsByOrder.TryGetValue(order.Id, out var list) ? list : new List<string>();
            var reportOrder = new ReconciliationOrder
            {
                OrderId = order.Id,
                Status = order.Status,
                PaymentStatus = order.Payment?.Status ?? PaymentStatuses.Unpaid,
                Total = CardNormalizer.RoundMoney(order.Total()),
                Currency = !string.IsNullOrWhiteSpace(order.Payment?.Currency) ? order.Payment!.Currency : RequireCurrency(),
                PayPalOrderId = order.Payment?.PayPalOrderId,
                AuthorizationId = order.Payment?.AuthorizationId,
                CaptureId = order.Payment?.CaptureId,
                OrderDate = order.OrderDate,
                MatchedTransactionIds = matchedIds,
                Matched = matchedIds.Count > 0
            };
            report.Orders.Add(reportOrder);
            if (!reportOrder.Matched)
            {
                report.UnmatchedOrders.Add(reportOrder);
            }
        }

        report.Summary = new ReconciliationSummary
        {
            PayPalTransactionCount = report.Transactions.Count,
            EshopOrderCount = report.Orders.Count,
            MatchedTransactionCount = report.Transactions.Count(t => t.Matched),
            MatchedOrderCount = report.Orders.Count(o => o.Matched),
            UnmatchedPayPalTransactionCount = report.UnmatchedPayPalTransactions.Count,
            UnmatchedOrderCount = report.UnmatchedOrders.Count
        };

        return report;
    }

    private async Task<Order> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await _context.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

        if (order == null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        return order;
    }

    private async Task ReauthorizeAsync(
        Order order,
        decimal amount,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var payment = order.Payment!;
        PayPalAuthorizationResult reauthorization;
        try
        {
            reauthorization = await _payPalClient.ReauthorizeAsync(
                payment.AuthorizationId!,
                amount,
                currency,
                $"eshop-fulfil-{order.Id}-reauthorize-{payment.AuthorizationId}",
                cancellationToken);
        }
        catch (PayPalApprovalRequiredException ex)
        {
            throw new PaymentOperationException(409, "PAYER_APPROVAL_REQUIRED", ex.Message, ex);
        }
        catch (PayPalApiException ex)
        {
            throw BuildNotRenewableException(order, ex, ex.Message);
        }

        payment.SetReauthorization(
            string.IsNullOrWhiteSpace(reauthorization.AuthorizationId) ? payment.AuthorizationId! : reauthorization.AuthorizationId,
            string.IsNullOrWhiteSpace(reauthorization.Status) ? "CREATED" : reauthorization.Status,
            reauthorization.Amount > 0m ? reauthorization.Amount : amount,
            reauthorization.CreatedAt ?? now,
            reauthorization.ExpiresAt);

        await _context.SaveChangesAsync(cancellationToken);
    }

    private static bool IsAuthorizationStale(OrderPayment payment, DateTimeOffset now)
    {
        if (payment.AuthorizationExpiresAt.HasValue && now >= payment.AuthorizationExpiresAt.Value)
        {
            return true;
        }

        if (payment.AuthorizationCreatedAt.HasValue && now >= payment.AuthorizationCreatedAt.Value.AddDays(3))
        {
            return true;
        }

        return false;
    }

    private static bool IsAuthorizationExpiredError(PayPalApiException ex)
    {
        var text = string.Join(" ", new[] { ex.ErrorName, ex.Message }.Concat(ex.Issues));
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
               || text.Contains("VOIDED", StringComparison.OrdinalIgnoreCase)
               || text.Contains("AUTHORIZATION_NOT_FOUND", StringComparison.OrdinalIgnoreCase)
               || text.Contains("INVALID_RESOURCE_ID", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var text = string.Join(" ", new[] { ex.ErrorName, ex.Message }.Concat(ex.Issues));
        return text.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
               || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static PaymentOperationException BuildNotRenewableException(Order order, PayPalApiException? payPalError, string detail)
    {
        var authId = order.Payment?.AuthorizationId ?? "(none)";
        var debugId = string.IsNullOrWhiteSpace(payPalError?.DebugId) ? string.Empty : $" (PayPal debug_id: {payPalError!.DebugId})";
        var issues = payPalError != null && payPalError.Issues.Count > 0 ? $" PayPal issues: {string.Join(", ", payPalError.Issues)}." : string.Empty;
        var message = $"Order {order.Id} payment authorization {authId} can no longer be renewed: {detail}{issues}{debugId}. " +
                      "The authorization has expired or its 29-day reauthorization window has passed. " +
                      "Cancel the order and ask the customer to place a new order with a new payment.";
        return new PaymentOperationException(409, "AUTHORIZATION_NOT_RENEWABLE", message, payPalError);
    }

    private static PaymentOperationException MapPayPalError(PayPalApiException ex, string operation)
    {
        var statusCode = ex.StatusCode switch
        {
            400 => 400,
            404 => 404,
            409 => 409,
            422 => 422,
            401 or 403 => 502,
            _ => 502
        };

        var code = string.IsNullOrWhiteSpace(ex.ErrorName) ? "PAYPAL_ERROR" : ex.ErrorName!;
        var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" (PayPal debug_id: {ex.DebugId})";
        var issues = ex.Issues.Count > 0 ? $" Issues: {string.Join(", ", ex.Issues)}." : string.Empty;
        var message = $"PayPal {operation} failed: {ex.Message}{issues}{debug}";
        return new PaymentOperationException(statusCode, code, message, ex);
    }

    private string RequireCurrency()
    {
        if (string.IsNullOrWhiteSpace(_settings.Currency))
        {
            throw new PaymentOperationException(500, "PAYPAL_CURRENCY_NOT_CONFIGURED", "PayPal:Currency is not configured.");
        }
        return _settings.Currency.Trim();
    }

    private static bool IsOrderRelevantToRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        var payment = order.Payment;
        if (payment == null)
        {
            return false;
        }

        var hasPaymentActivity = !string.IsNullOrWhiteSpace(payment.PayPalOrderId)
                                 || !string.IsNullOrWhiteSpace(payment.AuthorizationId)
                                 || !string.IsNullOrWhiteSpace(payment.CaptureId)
                                 || payment.Refunds.Count > 0;
        if (!hasPaymentActivity)
        {
            return false;
        }

        static bool InRange(DateTimeOffset value, DateTimeOffset start, DateTimeOffset end) => value >= start && value <= end;

        return InRange(order.OrderDate, from, to)
               || (payment.AuthorizationCreatedAt.HasValue && InRange(payment.AuthorizationCreatedAt.Value, from, to))
               || (payment.CapturedAt.HasValue && InRange(payment.CapturedAt.Value, from, to))
               || payment.Refunds.Any(r => InRange(r.CreatedAt, from, to));
    }

    private static void AddLookup(Dictionary<string, int> lookup, string? key, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            lookup[key!] = orderId;
        }
    }

    private static int? FindMatchingOrderId(PayPalTransaction transaction, Dictionary<string, int> lookup)
    {
        foreach (var candidate in new[]
                 {
                     transaction.InvoiceId,
                     transaction.CustomField,
                     transaction.TransactionId,
                     transaction.PayPalReferenceId
                 })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (lookup.TryGetValue(candidate!, out var orderId))
            {
                return orderId;
            }

            if (TryParseOrderId(candidate!, out var parsedOrderId) && lookup.TryGetValue($"ESW-{parsedOrderId}", out var parsedMatch))
            {
                return parsedMatch;
            }
        }

        return null;
    }

    private static bool TryParseOrderId(string value, out int orderId)
    {
        orderId = 0;
        var text = value.Trim();
        if (text.StartsWith("ESW-", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..];
            var separator = text.IndexOf('-');
            if (separator > 0)
            {
                text = text[..separator];
            }
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out orderId) && orderId > 0;
        }

        if (text.StartsWith("eshop-order-", StringComparison.OrdinalIgnoreCase))
        {
            text = text[12..];
            var separator = text.IndexOf('-');
            if (separator > 0)
            {
                text = text[..separator];
            }
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out orderId) && orderId > 0;
        }

        return false;
    }

    private static string ComputeSha256Hex(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string BuildMerchantCustomerId(string buyerId)
    {
        var sanitized = Regex.Replace(buyerId.Trim(), "[^0-9A-Za-z\\-_.]", "-");
        if (sanitized.Length == 0)
        {
            sanitized = "customer";
        }
        if (sanitized.Length <= 64)
        {
            return sanitized;
        }

        var hash = ComputeSha256Hex(buyerId);
        return "cust-" + hash[..59];
    }
}
