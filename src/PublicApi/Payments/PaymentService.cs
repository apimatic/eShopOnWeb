using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Common;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalClient _payPalClient;
    private readonly IOptions<PayPalOptions> _options;
    private readonly PaymentConcurrencyGuard _guard;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext db,
        PayPalClient payPalClient,
        IOptions<PayPalOptions> options,
        PaymentConcurrencyGuard guard,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _payPalClient = payPalClient;
        _options = options;
        _guard = guard;
        _logger = logger;
    }

    private string Currency => string.IsNullOrWhiteSpace(_options.Value.Currency) ? "USD" : _options.Value.Currency.Trim().ToUpperInvariant();

    public async Task<CreateOrderResponse> CreateOrderAsync(
        string buyerId,
        CreateOrderRequest request,
        CancellationToken cancellationToken)
    {
        var itemRequests = request.ResolveItems();
        if (itemRequests.Count == 0)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "At least one order item is required.");
        }

        var resolved = itemRequests
            .Select(i => new { Id = i.ResolveCatalogItemId(), Quantity = i.ResolveQuantity() })
            .ToList();

        if (resolved.Any(i => i.Id <= 0 || i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Each order item must have a positive catalogItemId and quantity.");
        }

        var grouped = resolved
            .GroupBy(i => i.Id)
            .Select(g => new { CatalogItemId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .ToList();

        var catalogItemIds = grouped.Select(g => g.CatalogItemId).ToList();
        var catalogItems = await _db.CatalogItems
            .Where(c => catalogItemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        if (catalogItems.Count != catalogItemIds.Count)
        {
            var missing = catalogItemIds.Except(catalogItems.Select(c => c.Id)).ToList();
            throw new PaymentOperationException(
                400,
                "CATALOG_ITEM_NOT_FOUND",
                $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = grouped.Select(g =>
        {
            var catalogItem = catalogItems.First(c => c.Id == g.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            return new OrderItem(itemOrdered, catalogItem.Price, g.Quantity);
        }).ToList();

        var address = ResolveAddress(request.ShippingAddress);
        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        return new CreateOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = "AwaitingPayment",
            Total = Money.Round(order.Total(), Currency),
            Currency = Currency,
            OrderDate = order.OrderDate,
            Items = MapOrderItems(order)
        };
    }

    public async Task<PayOrderResponse> PayOrderAsync(
        string buyerId,
        PayOrderRequest request,
        CancellationToken cancellationToken)
    {
        using var _ = await _guard.AcquireAsync(request.OrderId, cancellationToken);

        var order = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .FirstOrDefaultAsync(o => o.Id == request.OrderId && o.BuyerId == buyerId, cancellationToken);

        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (order.Status == OrderFulfillmentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", "Order has been cancelled and cannot be paid.");
        }

        if (order.Payment is not null && order.Payment.Status == OrderPaymentStatus.Authorized)
        {
            return MapPayResponse(order, order.Payment);
        }

        if (order.Status == OrderFulfillmentStatus.Fulfilled
            || (order.Payment is not null && order.Payment.Status is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded))
        {
            throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", "Order has already been paid and fulfilled.");
        }

        var paymentMethodId = request.ResolvePaymentMethodId();
        var cardInput = request.ResolveCard();
        if (paymentMethodId.HasValue && cardInput is not null)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Provide either card details or a saved paymentMethodId, not both.");
        }

        if (!paymentMethodId.HasValue && cardInput is null)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Provide card details or a saved paymentMethodId.");
        }

        PaymentMethod? savedPaymentMethod = null;
        PayPalCardDetails? card = null;
        string? vaultId = null;

        if (paymentMethodId.HasValue)
        {
            savedPaymentMethod = await _db.PaymentMethods
                .FirstOrDefaultAsync(p => p.Id == paymentMethodId.Value && p.BuyerId == buyerId, cancellationToken);
            if (savedPaymentMethod is null || string.IsNullOrWhiteSpace(savedPaymentMethod.ProviderTokenId))
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
            }

            vaultId = savedPaymentMethod.ProviderTokenId;
        }
        else
        {
            card = PaymentInputHelper.ToPayPalCard(cardInput);
        }

        var currency = Currency;
        var amount = Money.Round(order.Total(), currency);
        if (amount <= 0m)
        {
            throw new PaymentOperationException(400, "INVALID_ORDER_TOTAL", "Order total must be greater than zero.");
        }

        var invoiceId = $"ESW-ORDER-{order.Id}-{Guid.NewGuid():N}";
        var customId = invoiceId;
        var paypalOrder = await _payPalClient.CreateOrderAsync(
            amount,
            currency,
            invoiceId,
            customId,
            Guid.NewGuid().ToString("N"),
            cancellationToken);

        if (paypalOrder.PayerActionRequired)
        {
            throw new PaymentOperationException(
                409,
                "PAYER_ACTION_REQUIRED",
                "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
        }

        var authorization = await _payPalClient.AuthorizeOrderAsync(
            paypalOrder.Id,
            card,
            vaultId,
            Guid.NewGuid().ToString("N"),
            cancellationToken);

        if (authorization.PayerActionRequired)
        {
            throw new PaymentOperationException(
                409,
                "PAYER_ACTION_REQUIRED",
                "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
        }

        if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
        {
            throw new PaymentOperationException(422, "AUTHORIZATION_FAILED", "PayPal did not return an authorization for the order.");
        }

        if (!string.Equals(authorization.AuthorizationStatus, "CREATED", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(authorization.AuthorizationStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                422,
                "AUTHORIZATION_DECLINED",
                $"PayPal authorization was not successful (status: {authorization.AuthorizationStatus}).");
        }

        var authorizedAmount = authorization.Amount > 0m ? Money.Round(authorization.Amount, currency) : amount;
        if (authorizedAmount != amount)
        {
            throw new PaymentOperationException(
                502,
                "AUTHORIZATION_AMOUNT_MISMATCH",
                $"PayPal authorized {Money.Format(authorizedAmount, currency)} {currency} but the order total is {Money.Format(amount, currency)} {currency}.");
        }

        var payment = order.Payment ?? new OrderPayment(order.Id, amount, currency);
        if (order.Payment is null)
        {
            _db.OrderPayments.Add(payment);
        }

        payment.MarkAuthorized(
            authorization.OrderId,
            invoiceId,
            authorization.AuthorizationId,
            authorization.AuthorizationStatus,
            authorization.ExpirationTime,
            authorizedAmount,
            savedPaymentMethod?.Id);
        order.MarkAuthorized();
        await _db.SaveChangesAsync(cancellationToken);

        return MapPayResponse(order, payment);
    }

    public async Task<FulfilOrderResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _guard.AcquireAsync(orderId, cancellationToken);

        var order = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (order.Status == OrderFulfillmentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", "A cancelled order cannot be fulfilled.");
        }

        var payment = order.Payment;
        if (order.Status == OrderFulfillmentStatus.Fulfilled
            && payment is not null
            && payment.Status is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            return MapFulfilResponse(order, payment);
        }

        if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId) || payment.Status != OrderPaymentStatus.Authorized)
        {
            throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED", "Order has no active payment authorization to capture.");
        }

        var currency = payment.Currency;
        var amount = Money.Round(payment.AuthorizedAmount ?? payment.Amount, currency);
        var invoiceId = payment.InvoiceId ?? $"ESW-ORDER-{order.Id}";
        var customId = invoiceId;

        var stale = payment.AuthorizationExpiresAt.HasValue
            && payment.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow;
        if (stale)
        {
            await RenewAuthorizationAsync(order, payment, amount, currency, cancellationToken);
        }

        PayPalCaptureResult capture;
        try
        {
            capture = await _payPalClient.CaptureAuthorizationAsync(
                payment.AuthorizationId!,
                amount,
                currency,
                invoiceId,
                customId,
                $"eshop-capture-{payment.AuthorizationId}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsAuthorizationStaleError(ex))
        {
            await RenewAuthorizationAsync(order, payment, amount, currency, cancellationToken);
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    payment.AuthorizationId!,
                    amount,
                    currency,
                    invoiceId,
                    customId,
                    $"eshop-capture-{payment.AuthorizationId}-{Guid.NewGuid():N}",
                    cancellationToken);
            }
            catch (PayPalApiException retryEx) when (IsAuthorizationStaleError(retryEx))
            {
                throw new PaymentOperationException(
                    409,
                    "AUTHORIZATION_CANNOT_BE_RENEWED",
                    $"The PayPal authorization for order {order.Id} has expired and could not be captured ({retryEx.ErrorName}: {retryEx.Message}). The order was not fulfilled. Operator action: obtain a new payment authorization from the shopper or cancel the order.",
                    new { orderId = order.Id, authorizationId = payment.AuthorizationId, paypalError = retryEx.ErrorName, debugId = retryEx.DebugId });
            }
        }

        if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                409,
                "CAPTURE_NOT_COMPLETED",
                $"PayPal capture for order {order.Id} returned status {capture.Status}; the order was not fulfilled.");
        }

        var capturedAt = capture.CreateTime ?? DateTimeOffset.UtcNow;
        var capturedAmount = Money.Round(capture.Amount > 0m ? capture.Amount : amount, currency);
        payment.MarkCapture(
            capture.Id,
            capture.Status,
            capturedAmount,
            capture.Fee.HasValue ? Money.Round(capture.Fee.Value, currency) : null,
            capture.Net.HasValue ? Money.Round(capture.Net.Value, currency) : null,
            capturedAt);
        order.MarkFulfilled(DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(cancellationToken);

        return MapFulfilResponse(order, payment);
    }

    public async Task<CancelOrderResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _guard.AcquireAsync(orderId, cancellationToken);

        var order = await _db.Orders
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        if (order.Status == OrderFulfillmentStatus.Cancelled)
        {
            return MapCancelResponse(order, order.Payment);
        }

        var payment = order.Payment;
        if (order.Status == OrderFulfillmentStatus.Fulfilled
            || (payment is not null && (payment.Status is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded || !string.IsNullOrWhiteSpace(payment.CaptureId))))
        {
            throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", "A fulfilled order cannot be cancelled.");
        }

        if (payment is not null && payment.Status == OrderPaymentStatus.Authorized && !string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            try
            {
                var voidResult = await _payPalClient.VoidAuthorizationAsync(
                    payment.AuthorizationId,
                    $"eshop-void-{payment.AuthorizationId}",
                    cancellationToken);
                payment.MarkCancelled(string.IsNullOrWhiteSpace(voidResult.Status) ? "VOIDED" : voidResult.Status);
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
            {
                payment.MarkCancelled("VOIDED");
            }
        }
        else if (payment is not null)
        {
            payment.MarkCancelled(payment.AuthorizationStatus);
        }

        order.MarkCancelled(DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(cancellationToken);

        return MapCancelResponse(order, payment);
    }

    public async Task<RefundOrderResponse> RefundOrderAsync(
        string buyerId,
        RefundOrderRequest request,
        CancellationToken cancellationToken)
    {
        using var _ = await _guard.AcquireAsync(request.OrderId, cancellationToken);

        var order = await _db.Orders
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .FirstOrDefaultAsync(o => o.Id == request.OrderId && o.BuyerId == buyerId, cancellationToken);

        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        var payment = order.Payment;
        if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId) || !payment.CapturedAmount.HasValue)
        {
            throw new PaymentOperationException(409, "ORDER_NOT_CAPTURED", "Order has not been fulfilled and captured; there is nothing to refund.");
        }

        var idempotencyKey = request.ResolveIdempotencyKey();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "A non-empty idempotency key is required for refunds.");
        }

        var existing = payment.Refunds.FirstOrDefault(r =>
            string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing is not null)
        {
            return MapRefundResponse(order, payment, existing);
        }

        var currency = payment.Currency;
        var capturedAmount = Money.Round(payment.CapturedAmount.Value, currency);
        var remaining = Money.Round(capturedAmount - payment.RefundedAmount, currency);
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, "ALREADY_REFUNDED", "Order has already been fully refunded.");
        }

        decimal amount;
        if (request.Amount.HasValue)
        {
            if (request.Amount.Value <= 0m)
            {
                throw new PaymentOperationException(400, "VALIDATION_ERROR", "Refund amount must be greater than zero.");
            }

            var requestedAmount = Money.Round(request.Amount.Value, currency);
            if (requestedAmount <= 0m)
            {
                throw new PaymentOperationException(400, "VALIDATION_ERROR", "Refund amount must be greater than zero.");
            }

            if (requestedAmount > remaining)
            {
                throw new PaymentOperationException(
                    422,
                    "REFUND_EXCEEDS_CAPTURED_AMOUNT",
                    $"Refund amount {Money.Format(requestedAmount, currency)} {currency} exceeds the remaining refundable amount {Money.Format(remaining, currency)} {currency}.",
                    new { orderId = order.Id, capturedAmount, alreadyRefunded = payment.RefundedAmount, remainingRefundableAmount = remaining });
            }

            amount = requestedAmount;
        }
        else
        {
            amount = remaining;
        }

        var paypalRequestId = BuildPayPalRequestId($"refund-{payment.CaptureId}-{idempotencyKey}");
        var note = PaymentInputHelper.FirstNonEmpty(request.Note, request.Reason);
        var refundInvoiceId = payment.InvoiceId ?? $"ESW-ORDER-{order.Id}";
        var refund = await _payPalClient.RefundCaptureAsync(
            payment.CaptureId,
            amount,
            currency,
            paypalRequestId,
            refundInvoiceId,
            refundInvoiceId,
            note,
            cancellationToken);

        if (string.Equals(refund.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(refund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                409,
                "REFUND_FAILED",
                $"PayPal refund failed with status {refund.Status}.");
        }

        var providerRefundId = string.IsNullOrWhiteSpace(refund.Id)
            ? Guid.NewGuid().ToString("N")
            : refund.Id;
        var savedRefund = payment.AddRefund(
            providerRefundId,
            idempotencyKey,
            amount,
            currency,
            string.IsNullOrWhiteSpace(refund.Status) ? "COMPLETED" : refund.Status,
            note);
        await _db.SaveChangesAsync(cancellationToken);

        return MapRefundResponse(order, payment, savedRefund);
    }

    public async Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var response = new MyOrdersResponse();
        foreach (var order in orders)
        {
            response.Orders.Add(MapOrderSummary(order, Currency));
        }

        return response;
    }

    public async Task<SavePaymentMethodResponse> SavePaymentMethodAsync(
        string buyerId,
        SavePaymentMethodRequest request,
        CancellationToken cancellationToken)
    {
        var card = PaymentInputHelper.ToPayPalCard(request.ResolveCard());
        var token = await _payPalClient.CreatePaymentTokenAsync(
            card,
            ToMerchantCustomerId(buyerId),
            Guid.NewGuid().ToString("N"),
            cancellationToken);

        if (string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentOperationException(502, "VAULT_TOKEN_FAILED", "PayPal did not return a payment token id.");
        }

        var last4 = token.Last4;
        if (string.IsNullOrWhiteSpace(last4) && card.Number.Length >= 4)
        {
            last4 = card.Number[^4..];
        }

        var entity = new PaymentMethod(
            buyerId,
            token.Id,
            string.IsNullOrWhiteSpace(token.Brand) ? "UNKNOWN" : token.Brand,
            last4,
            string.IsNullOrWhiteSpace(token.Expiry) ? card.Expiry : token.Expiry,
            token.CardholderName ?? card.Name,
            PaymentInputHelper.FirstNonEmpty(request.Alias, token.Brand));

        _db.PaymentMethods.Add(entity);
        await _db.SaveChangesAsync(cancellationToken);

        return new SavePaymentMethodResponse
        {
            PaymentMethodId = entity.Id,
            Brand = entity.Brand,
            Last4 = entity.Last4 ?? string.Empty,
            Expiry = entity.Expiry,
            CardholderName = entity.CardholderName,
            Alias = entity.Alias,
            MaskedNumber = Mask(entity.Last4),
            CreatedAt = entity.CreatedAt
        };
    }

    public async Task<ListPaymentMethodsResponse> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _db.PaymentMethods
            .AsNoTracking()
            .Where(p => p.BuyerId == buyerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        var response = new ListPaymentMethodsResponse();
        foreach (var method in methods)
        {
            response.PaymentMethods.Add(new PaymentMethodResponse
            {
                PaymentMethodId = method.Id,
                Brand = method.Brand,
                Last4 = method.Last4 ?? string.Empty,
                Expiry = method.Expiry,
                CardholderName = method.CardholderName,
                Alias = method.Alias,
                MaskedNumber = Mask(method.Last4),
                CreatedAt = method.CreatedAt
            });
        }

        return response;
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var method = await _db.PaymentMethods
            .FirstOrDefaultAsync(p => p.Id == paymentMethodId && p.BuyerId == buyerId, cancellationToken);
        if (method is null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(method.ProviderTokenId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
            _logger.LogInformation("PayPal vault token {TokenId} was already deleted; removing local payment method {PaymentMethodId}.", method.ProviderTokenId, method.Id);
        }
        catch (PayPalApiException ex)
        {
            _logger.LogWarning(ex, "PayPal vault token deletion failed for local payment method {PaymentMethodId}; removing it locally anyway.", method.Id);
        }

        _db.PaymentMethods.Remove(method);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationResponse> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (to <= from)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "The 'to' date-time must be after the 'from' date-time.");
        }

        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        var transactions = await FetchAllPayPalTransactionsAsync(fromUtc, toUtc, cancellationToken);

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .ToListAsync(cancellationToken);

        var providerIdMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            if (order.Payment is null)
            {
                continue;
            }

            AddProviderId(providerIdMap, order.Payment.ProviderOrderId, order.Id);
            AddProviderId(providerIdMap, order.Payment.InvoiceId, order.Id);
            AddProviderId(providerIdMap, order.Payment.AuthorizationId, order.Id);
            AddProviderId(providerIdMap, order.Payment.CaptureId, order.Id);
            foreach (var refund in order.Payment.Refunds)
            {
                AddProviderId(providerIdMap, refund.ProviderRefundId, order.Id);
            }
        }

        int? MatchOrder(PayPalTransaction transaction)
        {
            foreach (var candidate in new[]
                     {
                         transaction.InvoiceId,
                         transaction.CustomField,
                         transaction.TransactionId,
                         transaction.ReferenceId
                     })
            {
                if (!string.IsNullOrWhiteSpace(candidate)
                    && providerIdMap.TryGetValue(candidate.Trim(), out var orderId))
                {
                    return orderId;
                }
            }

            return null;
        }

        var transactionItems = new List<ReconciliationPayPalTransaction>();
        foreach (var transaction in transactions)
        {
            var matchedOrderId = MatchOrder(transaction);
            transactionItems.Add(new ReconciliationPayPalTransaction
            {
                TransactionId = transaction.TransactionId,
                ReferenceId = transaction.ReferenceId,
                ReferenceIdType = transaction.ReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                Fee = transaction.Fee,
                InitiationDate = transaction.InitiationDate,
                InvoiceId = transaction.InvoiceId,
                CustomId = transaction.CustomField,
                Note = transaction.TransactionNote,
                InstrumentType = transaction.InstrumentType,
                InstrumentSubType = transaction.InstrumentSubType,
                MatchedOrderId = matchedOrderId,
                Matched = matchedOrderId.HasValue,
                Discrepancy = matchedOrderId.HasValue ? null : "NoMatchingEShopOrder"
            });
        }

        bool InRange(DateTimeOffset? value) => value.HasValue && value.Value >= fromUtc && value.Value <= toUtc;

        var orderItems = new List<ReconciliationEshopOrder>();
        foreach (var order in orders.Where(o => o.Payment is not null))
        {
            var payment = order.Payment!;
            var relevant = InRange(order.OrderDate)
                || InRange(payment.CreatedAt)
                || InRange(payment.CapturedAt)
                || payment.Refunds.Any(r => InRange(r.CreatedAt));
            if (!relevant)
            {
                continue;
            }

            var matchedTransactionIds = transactionItems
                .Where(t => t.MatchedOrderId == order.Id)
                .Select(t => t.TransactionId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var matched = matchedTransactionIds.Count > 0;
            orderItems.Add(new ReconciliationEshopOrder
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                PaymentStatus = payment.Status.ToString(),
                Total = Money.Round(order.Total(), payment.Currency),
                Currency = payment.Currency,
                OrderDate = order.OrderDate,
                PayPalOrderId = payment.ProviderOrderId,
                InvoiceId = payment.InvoiceId,
                AuthorizationId = payment.AuthorizationId,
                CaptureId = payment.CaptureId,
                CapturedAmount = payment.CapturedAmount,
                RefundedAmount = payment.RefundedAmount,
                MatchedTransactionIds = matchedTransactionIds,
                Matched = matched,
                Discrepancy = matched ? null : "NoMatchingPayPalTransaction"
            });
        }

        var response = new ReconciliationResponse
        {
            From = from,
            To = to,
            PayPalTransactions = transactionItems,
            EshopOrders = orderItems,
            UnmatchedPayPalTransactions = transactionItems.Where(t => !t.Matched).ToList(),
            UnmatchedEshopOrders = orderItems.Where(o => !o.Matched).ToList()
        };
        response.Summary = new ReconciliationSummary
        {
            PayPalTransactionCount = transactionItems.Count,
            EshopOrderCount = orderItems.Count,
            MatchedTransactionCount = transactionItems.Count(t => t.Matched),
            MatchedOrderCount = orderItems.Count(o => o.Matched),
            UnmatchedPayPalTransactionCount = response.UnmatchedPayPalTransactions.Count,
            UnmatchedEshopOrderCount = response.UnmatchedEshopOrders.Count
        };

        return response;
    }

    private async Task<List<PayPalTransaction>> FetchAllPayPalTransactionsAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var transactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        var effectiveTo = toUtc > now ? now : toUtc;
        if (fromUtc >= effectiveTo)
        {
            return transactions;
        }

        var cursor = fromUtc;

        while (cursor < effectiveTo)
        {
            var candidateEnd = cursor.AddDays(30);
            var windowEnd = candidateEnd < effectiveTo ? candidateEnd : effectiveTo;
            var page = 1;

            while (true)
            {
                PayPalTransactionSearchResult result;
                try
                {
                    result = await _payPalClient.SearchTransactionsAsync(
                        cursor,
                        windowEnd,
                        page,
                        pageSize,
                        cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.StatusCode == 400
                    && ex.Message.Contains("Data for the given start date is not available", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                foreach (var transaction in result.Transactions)
                {
                    var key = string.Join(
                        "|",
                        transaction.TransactionId,
                        transaction.ReferenceId,
                        transaction.EventCode,
                        transaction.Status,
                        transaction.InitiationDate?.ToString("O"),
                        transaction.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (seen.Add(key))
                    {
                        transactions.Add(transaction);
                    }
                }

                if (result.Transactions.Count == 0)
                {
                    break;
                }

                if (result.TotalPages.HasValue)
                {
                    if (result.TotalPages.Value <= 0 || page >= result.TotalPages.Value)
                    {
                        break;
                    }
                }
                else if (result.Transactions.Count < pageSize)
                {
                    break;
                }

                page++;
                if (page > 10000)
                {
                    throw new PaymentOperationException(502, "RECONCILIATION_PAGINATION_LIMIT", "PayPal transaction search exceeded the maximum page limit.");
                }
            }

            if (windowEnd >= effectiveTo)
            {
                break;
            }

            cursor = windowEnd;
        }

        return transactions;
    }

    private async Task RenewAuthorizationAsync(
        Order order,
        OrderPayment payment,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var reauthorized = await _payPalClient.ReauthorizeAuthorizationAsync(
                payment.AuthorizationId!,
                amount,
                currency,
                $"eshop-order-{order.Id}-reauthorize-{Guid.NewGuid():N}",
                cancellationToken);

            if (string.IsNullOrWhiteSpace(reauthorized.AuthorizationId)
                || (!string.Equals(reauthorized.Status, "CREATED", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(reauthorized.Status, "PENDING", StringComparison.OrdinalIgnoreCase)))
            {
                throw new PaymentOperationException(
                    409,
                    "AUTHORIZATION_CANNOT_BE_RENEWED",
                    $"The PayPal authorization for order {order.Id} has expired and could not be renewed (status: {reauthorized.Status}). The order was not fulfilled. Operator action: obtain a new payment authorization from the shopper or cancel the order.",
                    new { orderId = order.Id, authorizationId = payment.AuthorizationId });
            }

            payment.UpdateAuthorization(
                reauthorized.AuthorizationId,
                reauthorized.Status,
                reauthorized.ExpirationTime,
                reauthorized.Amount.HasValue ? Money.Round(reauthorized.Amount.Value, currency) : payment.AuthorizedAmount);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                409,
                "AUTHORIZATION_CANNOT_BE_RENEWED",
                $"The PayPal authorization for order {order.Id} has expired and could not be renewed ({ex.ErrorName}: {ex.Message}). The order was not fulfilled. Operator action: obtain a new payment authorization from the shopper or cancel the order.",
                new { orderId = order.Id, authorizationId = payment.AuthorizationId, paypalError = ex.ErrorName, debugId = ex.DebugId });
        }
    }

    private static bool IsAuthorizationStaleError(PayPalApiException ex)
    {
        var text = string.Join(" ", new[] { ex.ErrorName, ex.Message }.Concat(ex.Issues)).ToUpperInvariant();
        return text.Contains("EXPIRED")
            || text.Contains("VOIDED")
            || text.Contains("CANNOT_BE_CAPTURED")
            || text.Contains("NOT_CAPTURABLE");
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var text = string.Join(" ", new[] { ex.ErrorName, ex.Message }.Concat(ex.Issues)).ToUpperInvariant();
        return text.Contains("ALREADY_VOIDED") || (text.Contains("VOIDED") && ex.StatusCode == 422);
    }

    private static string BuildPayPalRequestId(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"eshop-{hex}";
    }

    private static string ToMerchantCustomerId(string buyerId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(buyerId));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"eshop-{hex[..32]}";
    }

    private static void AddProviderId(Dictionary<string, int> map, string? providerId, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            map[providerId] = orderId;
        }
    }

    private static string Mask(string? last4)
    {
        return $"**** **** **** {last4 ?? string.Empty}".TrimEnd();
    }

    private static Address ResolveAddress(ShippingAddressRequest? input)
    {
        return new Address(
            PaymentInputHelper.FirstNonEmpty(input?.Street, input?.AddressLine1) ?? "123 Main St",
            PaymentInputHelper.FirstNonEmpty(input?.City, input?.AdminArea2) ?? "San Jose",
            PaymentInputHelper.FirstNonEmpty(input?.State, input?.AdminArea1) ?? "CA",
            PaymentInputHelper.FirstNonEmpty(input?.Country, input?.CountryCode) ?? "US",
            PaymentInputHelper.FirstNonEmpty(input?.ZipCode, input?.PostalCode) ?? "95131");
    }

    private static List<OrderItemResponse> MapOrderItems(Order order)
    {
        return order.OrderItems.Select(i => new OrderItemResponse
        {
            CatalogItemId = i.ItemOrdered.CatalogItemId,
            ProductName = i.ItemOrdered.ProductName,
            UnitPrice = i.UnitPrice,
            Quantity = i.Units,
            LineTotal = i.UnitPrice * i.Units
        }).ToList();
    }

    private static ShippingAddressResponse MapAddress(Address address)
    {
        return new ShippingAddressResponse
        {
            Street = address.Street,
            City = address.City,
            State = address.State,
            Country = address.Country,
            ZipCode = address.ZipCode
        };
    }

    private static PayOrderResponse MapPayResponse(Order order, OrderPayment payment)
    {
        return new PayOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = payment.Status.ToString(),
            PaymentState = payment.Status.ToString(),
            AuthorizationId = payment.AuthorizationId ?? string.Empty,
            AuthorizationStatus = payment.AuthorizationStatus ?? string.Empty,
            AuthorizedAmount = payment.AuthorizedAmount ?? payment.Amount,
            Currency = payment.Currency,
            PayPalOrderId = payment.ProviderOrderId ?? string.Empty,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            PaymentMethodId = payment.PaymentMethodId
        };
    }

    private static FulfilOrderResponse MapFulfilResponse(Order order, OrderPayment payment)
    {
        var fee = payment.PayPalFee ?? 0m;
        var net = payment.NetAmount ?? 0m;
        return new FulfilOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = payment.Status.ToString(),
            PaymentState = payment.Status.ToString(),
            AuthorizationId = payment.AuthorizationId ?? string.Empty,
            AuthorizationStatus = payment.AuthorizationStatus ?? string.Empty,
            CaptureId = payment.CaptureId ?? string.Empty,
            CaptureStatus = payment.CaptureStatus ?? string.Empty,
            CapturedAmount = payment.CapturedAmount ?? 0m,
            PayPalFee = fee,
            FeeAmount = fee,
            NetAmount = net,
            NetProceeds = net,
            Currency = payment.Currency,
            RefundedAmount = payment.RefundedAmount,
            CapturedAt = payment.CapturedAt,
            FulfilledAt = order.FulfilledAt
        };
    }

    private static CancelOrderResponse MapCancelResponse(Order order, OrderPayment? payment)
    {
        return new CancelOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString() ?? "AwaitingPayment",
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            CancelledAt = order.CancelledAt
        };
    }

    private static RefundOrderResponse MapRefundResponse(Order order, OrderPayment payment, PaymentRefund refund)
    {
        var captured = payment.CapturedAmount ?? payment.Amount;
        var remaining = Money.Round(captured - payment.RefundedAmount, payment.Currency);
        return new RefundOrderResponse
        {
            OrderId = order.Id,
            RefundId = refund.ProviderRefundId,
            RefundStatus = refund.Status,
            Amount = refund.Amount,
            Currency = refund.Currency,
            TotalRefundedAmount = payment.RefundedAmount,
            RemainingRefundableAmount = remaining,
            CaptureId = payment.CaptureId ?? string.Empty,
            PaymentStatus = payment.Status.ToString(),
            CreatedAt = refund.CreatedAt
        };
    }

    private static OrderSummaryResponse MapOrderSummary(Order order, string defaultCurrency)
    {
        var payment = order.Payment;
        var paymentDto = payment is null ? null : new OrderPaymentResponse
        {
            Status = payment.Status.ToString(),
            Provider = payment.Provider,
            Currency = payment.Currency,
            Amount = payment.Amount,
            PayPalOrderId = payment.ProviderOrderId,
            InvoiceId = payment.InvoiceId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAmount = payment.AuthorizedAmount,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            FeeAmount = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            NetProceeds = payment.NetAmount,
            RefundedAmount = payment.RefundedAmount,
            RemainingRefundableAmount = payment.CapturedAmount.HasValue
                ? Money.Round(payment.CapturedAmount.Value - payment.RefundedAmount, payment.Currency)
                : null,
            CapturedAt = payment.CapturedAt,
            PaymentMethodId = payment.PaymentMethodId,
            CreatedAt = payment.CreatedAt,
            UpdatedAt = payment.UpdatedAt,
            Refunds = payment.Refunds.Select(r => new PaymentRefundResponse
            {
                RefundId = r.ProviderRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                Note = r.Note,
                CreatedAt = r.CreatedAt
            }).ToList()
        };

        return new OrderSummaryResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString() ?? "AwaitingPayment",
            Total = Money.Round(order.Total(), payment?.Currency ?? defaultCurrency),
            Currency = payment?.Currency ?? defaultCurrency,
            OrderDate = order.OrderDate,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            ShipToAddress = MapAddress(order.ShipToAddress),
            Items = MapOrderItems(order),
            Payment = paymentDto
        };
    }
}
