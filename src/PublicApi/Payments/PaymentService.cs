using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly IOptionsMonitor<PayPalOptions> _payPalOptions;
    private readonly PaymentOperationLock _operationLock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptionsMonitor<PayPalOptions> payPalOptions,
        PaymentOperationLock operationLock,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _payPalOptions = payPalOptions;
        _operationLock = operationLock;
        _logger = logger;
    }

    private string Currency
    {
        get
        {
            var currency = _payPalOptions.CurrentValue.Currency;
            if (string.IsNullOrWhiteSpace(currency))
            {
                throw new InvalidOperationException("PayPal:Currency is not configured.");
            }
            return currency.Trim().ToUpperInvariant();
        }
    }

    public async Task<OrderDto> CreateOrderAsync(string buyerId, CreateOrderInput input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }
        if (input.Items is null || input.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "INVALID_ORDER", "At least one catalog item is required.");
        }
        if (input.Items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "INVALID_ORDER", "Item quantities must be greater than zero.");
        }
        if (input.Items.Any(i => i.CatalogItemId <= 0))
        {
            throw new PaymentOperationException(400, "INVALID_ORDER", "Catalog item ids must be positive.");
        }

        var aggregated = input.Items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new CreateOrderItemInput(g.Key, g.Sum(x => x.Quantity)))
            .ToList();
        var catalogIds = aggregated.Select(i => i.CatalogItemId).ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missing = catalogIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(404, "CATALOG_ITEM_NOT_FOUND", $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in aggregated)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var addressInput = input.ShippingAddress;
        var address = addressInput is null
            ? new Address("N/A", "N/A", "N/A", "US", "00000")
            : new Address(
                string.IsNullOrWhiteSpace(addressInput.Street) ? "N/A" : addressInput.Street,
                string.IsNullOrWhiteSpace(addressInput.City) ? "N/A" : addressInput.City,
                string.IsNullOrWhiteSpace(addressInput.State) ? "N/A" : addressInput.State,
                string.IsNullOrWhiteSpace(addressInput.Country) ? "US" : addressInput.Country,
                string.IsNullOrWhiteSpace(addressInput.ZipCode) ? "00000" : addressInput.ZipCode);

        var order = new Order(buyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        var currency = Currency;
        var invoiceId = $"ES-{order.Id}-{Guid.NewGuid():N}";
        var payment = new PaymentRecord(order.Id, buyerId, order.Total(), currency, invoiceId);
        _context.Payments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for buyer with total {Total} {Currency}", order.Id, payment.Amount, currency);
        return MapOrder(order, payment);
    }

    public async Task<OrderDto> PayOrderAsync(string buyerId, int orderId, PayOrderInput input, CancellationToken cancellationToken)
    {
        using var _ = await _operationLock.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, buyerId, cancellationToken);
        var payment = await LoadPaymentAsync(orderId, cancellationToken);

        if (order.Status == OrderStatus.Cancelled || payment.Status == PaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {orderId} has been cancelled and cannot be paid.");
        }

        if (payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return MapOrder(order, payment);
        }

        if (input.PaymentMethodId.HasValue == (input.Card is not null))
        {
            throw new PaymentOperationException(400, "INVALID_PAYMENT_REQUEST", "Provide either paymentMethodId or card details, not both.");
        }

        PayPalSavedCardInput? savedCard = null;
        PayPalCardInput? directCard = null;
        if (input.PaymentMethodId.HasValue)
        {
            var saved = await _context.SavedPaymentMethods
                .FirstOrDefaultAsync(m => m.Id == input.PaymentMethodId.Value && m.BuyerId == buyerId, cancellationToken);
            if (saved is null)
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method was not found for this shopper.");
            }
            savedCard = new PayPalSavedCardInput(saved.PayPalTokenId, saved.CardholderName);
        }
        else if (input.Card is not null)
        {
            var validationError = ValidateCard(input.Card);
            if (validationError is not null)
            {
                throw new PaymentOperationException(400, "INVALID_CARD", validationError);
            }
            directCard = ToPayPalCardInput(input.Card, order);
        }

        if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            var created = await _payPalClient.CreateOrderAsync(
                payment.Amount,
                payment.Currency,
                order.Id,
                payment.InvoiceId,
                $"eshop-create-{payment.InvoiceId}",
                cancellationToken);
            payment.SetPayPalOrder(created.Id);
            await _context.SaveChangesAsync(cancellationToken);
        }

        try
        {
            var authorization = await _payPalClient.AuthorizeOrderAsync(
                payment.PayPalOrderId!,
                directCard,
                savedCard,
                $"eshop-authorize-{payment.InvoiceId}",
                cancellationToken);
            payment.SetAuthorization(authorization.Id, authorization.Status, authorization.ExpirationTime);
            order.MarkAuthorized();
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Authorized payment for order {OrderId} with authorization {AuthorizationId} status {Status}", order.Id, authorization.Id, authorization.Status);
            return MapOrder(order, payment);
        }
        catch (PayPalChallengeException ex)
        {
            payment.MarkFailed(ex.Message);
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED", ex.Message);
        }
        catch (PayPalApiException ex)
        {
            payment.MarkFailed(ex.Message);
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(422, "PAYMENT_AUTHORIZATION_FAILED", ex.Message);
        }
    }

    public async Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _operationLock.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, null, cancellationToken);
        var payment = await LoadPaymentAsync(orderId, cancellationToken);

        if (order.Status == OrderStatus.Cancelled || payment.Status == PaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        if (order.Status == OrderStatus.Fulfilled && !string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            return MapOrder(order, payment);
        }

        if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED", $"Order {orderId} has no authorized payment to capture. Pay for the order first.");
        }

        if (payment.AuthorizationExpiresAt.HasValue && payment.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow.AddSeconds(30))
        {
            await RenewAuthorizationAsync(order, payment, cancellationToken);
        }

        PayPalCaptureResult capture;
        try
        {
            capture = await _payPalClient.CaptureAuthorizationAsync(
                payment.AuthorizationId!,
                payment.Amount,
                payment.Currency,
                order.Id,
                payment.InvoiceId,
                $"eshop-capture-{payment.InvoiceId}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex))
        {
            await RenewAuthorizationAsync(order, payment, cancellationToken);
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    payment.AuthorizationId!,
                    payment.Amount,
                    payment.Currency,
                    order.Id,
                    payment.InvoiceId,
                    $"eshop-capture-{payment.InvoiceId}-r",
                    cancellationToken);
            }
            catch (PayPalApiException captureEx)
            {
                throw new PaymentOperationException(422, "CAPTURE_FAILED", $"PayPal could not capture the renewed authorization for order {orderId}: {captureEx.Message}");
            }
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(422, "CAPTURE_FAILED", $"PayPal could not capture payment for order {orderId}: {ex.Message}");
        }

        if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            payment.MarkFailed($"Capture {capture.Id} returned status {capture.Status}.");
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(422, "CAPTURE_NOT_COMPLETED", $"PayPal capture {capture.Id} for order {orderId} did not complete (status {capture.Status}).");
        }

        payment.SetCapture(capture.Id, capture.Status, capture.Amount, capture.PayPalFee, capture.NetAmount);
        payment.SetAuthorizationStatus("CAPTURED");
        order.MarkFulfilled();
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Fulfilled order {OrderId} and captured {Amount} {Currency} (capture {CaptureId}, fee {Fee}, net {Net})", order.Id, capture.Amount, capture.Currency, capture.Id, capture.PayPalFee, capture.NetAmount);
        return MapOrder(order, payment);
    }

    public async Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var _ = await _operationLock.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, null, cancellationToken);
        var payment = await LoadPaymentAsync(orderId, cancellationToken);

        if (order.Status == OrderStatus.Fulfilled || !string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", $"Order {orderId} has already been fulfilled. Use the refunds endpoint instead of cancelling.");
        }

        if (order.Status == OrderStatus.Cancelled || payment.Status == PaymentStatus.Cancelled)
        {
            return MapOrder(order, payment);
        }

        if (!string.IsNullOrWhiteSpace(payment.AuthorizationId) &&
            !string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var voidStatus = await _payPalClient.VoidAuthorizationAsync(payment.AuthorizationId!, $"eshop-void-{payment.InvoiceId}", cancellationToken);
                payment.SetAuthorizationStatus(string.IsNullOrWhiteSpace(voidStatus) ? "VOIDED" : voidStatus);
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
            {
                payment.SetAuthorizationStatus("VOIDED");
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(422, "VOID_FAILED", $"PayPal could not release the authorization for order {orderId}: {ex.Message}");
            }
        }

        payment.MarkCancelled();
        order.MarkCancelled();
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Cancelled order {OrderId}", order.Id);
        return MapOrder(order, payment);
    }

    public async Task<RefundResultDto> RefundOrderAsync(int orderId, RefundInput input, CancellationToken cancellationToken)
    {
        using var _ = await _operationLock.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, null, cancellationToken);
        var payment = await LoadPaymentAsync(orderId, cancellationToken);

        if (string.IsNullOrWhiteSpace(input.IdempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "A caller-supplied idempotencyKey is required for refunds.");
        }
        var key = input.IdempotencyKey!.Trim();
        if (key.Length > 256)
        {
            throw new PaymentOperationException(400, "INVALID_IDEMPOTENCY_KEY", "idempotencyKey must be 256 characters or fewer.");
        }

        if (string.IsNullOrWhiteSpace(payment.CaptureId) ||
            !string.Equals(payment.CaptureStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(payment.CaptureStatus, "PARTIALLY_REFUNDED", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(payment.CaptureStatus, "REFUNDED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409, "ORDER_NOT_CAPTURED", $"Order {orderId} has not been fulfilled and captured, so it cannot be refunded.");
        }

        var existing = payment.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, key, StringComparison.Ordinal));
        if (existing is not null)
        {
            return MapRefund(existing, order.Id, payment);
        }

        var remaining = payment.RefundableAmount();
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, "ALREADY_REFUNDED", $"Order {orderId} has already been fully refunded.");
        }

        var requested = input.Amount ?? remaining;
        requested = decimal.Round(requested, 2, MidpointRounding.AwayFromZero);
        if (requested <= 0m)
        {
            throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
        }
        if (requested > remaining)
        {
            throw new PaymentOperationException(422, "REFUND_EXCEEDS_CAPTURED", $"Refund amount {requested.ToString("F2", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("F2", CultureInfo.InvariantCulture)} for order {orderId}.");
        }

        PayPalRefundResult refund;
        try
        {
            refund = await _payPalClient.RefundCaptureAsync(
                payment.CaptureId!,
                requested,
                payment.Currency,
                payment.InvoiceId,
                key,
                input.Reason,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(422, "REFUND_FAILED", $"PayPal could not refund order {orderId}: {ex.Message}");
        }

        if (string.Equals(refund.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(refund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "REFUND_FAILED", $"PayPal refund {refund.Id} for order {orderId} returned status {refund.Status}.");
        }

        var refundAmount = refund.Amount > 0m ? refund.Amount : requested;
        var record = payment.AddRefund(refund.Id, key, refundAmount, refund.Status, input.Reason);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Refunded {Amount} {Currency} on order {OrderId} (refund {RefundId}, status {Status})", refundAmount, refund.Currency, order.Id, refund.Id, refund.Status);
        return MapRefund(record, order.Id, payment);
    }

    public async Task<IReadOnlyList<OrderDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _context.Orders
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.Payments
            .Where(p => orderIds.Contains(p.OrderId))
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);
        var paymentMap = payments.ToDictionary(p => p.OrderId);

        return orders.Select(o =>
        {
            if (!paymentMap.TryGetValue(o.Id, out var payment))
            {
                payment = new PaymentRecord(o.Id, o.BuyerId, o.Total(), Currency, $"ES-{o.Id}");
            }
            return MapOrder(o, payment);
        }).ToList();
    }

    public async Task<SavedPaymentMethodDto> SavePaymentMethodAsync(string buyerId, SaveCardInput input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }
        var validationError = ValidateCard(input.Card);
        if (validationError is not null)
        {
            throw new PaymentOperationException(400, "INVALID_CARD", validationError);
        }

        var requestId = $"eshop-setup-{Guid.NewGuid():N}";
        PayPalSetupTokenResult setupToken;
        try
        {
            setupToken = await _payPalClient.CreateSetupTokenAsync(buyerId, ToPayPalCardInput(input.Card, null), requestId, cancellationToken);
        }
        catch (PayPalChallengeException ex)
        {
            throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED", ex.Message);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(422, "CARD_VAULT_FAILED", $"PayPal could not save this card: {ex.Message}");
        }

        PayPalPaymentTokenResult paymentToken;
        try
        {
            paymentToken = await _payPalClient.CreatePaymentTokenAsync(buyerId, setupToken.Id, $"eshop-token-{Guid.NewGuid():N}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(422, "CARD_VAULT_FAILED", $"PayPal could not save this card: {ex.Message}");
        }

        var last4 = paymentToken.Last4 ?? setupToken.Last4 ?? Last4(input.Card.Number);
        var brand = paymentToken.Brand ?? setupToken.Brand ?? "CARD";
        var expiry = paymentToken.Expiry ?? setupToken.Expiry ?? NormalizeExpiry(input.Card.Expiry);
        var name = paymentToken.CardholderName ?? setupToken.CardholderName ?? input.Card.Name;

        var entity = new SavedPaymentMethod(buyerId, paymentToken.Id, brand, last4, expiry, name, input.Label);
        _context.SavedPaymentMethods.Add(entity);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Saved payment method {PaymentMethodId} for buyer with brand {Brand} last4 {Last4}", entity.Id, brand, last4);
        return MapSavedPaymentMethod(entity);
    }

    public async Task<IReadOnlyList<SavedPaymentMethodDto>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _context.SavedPaymentMethods
            .Where(m => m.BuyerId == buyerId)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken);
        return methods.Select(MapSavedPaymentMethod).ToList();
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var method = await _context.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);
        if (method is null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method was not found for this shopper.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(method.PayPalTokenId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(422, "PAYMENT_METHOD_DELETE_FAILED", $"PayPal could not delete the saved payment method: {ex.Message}");
        }

        _context.SavedPaymentMethods.Remove(method);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted payment method {PaymentMethodId} for buyer", paymentMethodId);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'to' date must be on or after the 'from' date.");
        }

        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        IReadOnlyList<PayPalTransactionInfo> transactions;
        try
        {
            transactions = await _payPalClient.SearchTransactionsAsync(fromUtc, toUtc, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(502, "PAYPAL_SEARCH_FAILED", $"PayPal transaction search failed: {ex.Message}");
        }

        var orders = await _context.Orders
            .Where(o => o.OrderDate >= fromUtc && o.OrderDate <= toUtc)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .OrderBy(o => o.OrderDate)
            .ThenBy(o => o.Id)
            .ToListAsync(cancellationToken);
        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.Payments
            .Where(p => orderIds.Contains(p.OrderId))
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);
        var paymentMap = payments.ToDictionary(p => p.OrderId);

        var tokenToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            if (!paymentMap.TryGetValue(order.Id, out var payment)) continue;
            AddToken(tokenToOrder, payment.PayPalOrderId, order.Id);
            AddToken(tokenToOrder, payment.AuthorizationId, order.Id);
            AddToken(tokenToOrder, payment.CaptureId, order.Id);
            AddToken(tokenToOrder, payment.InvoiceId, order.Id);
            AddToken(tokenToOrder, $"eshop-order-{order.Id}", order.Id);
            foreach (var refund in payment.Refunds)
            {
                AddToken(tokenToOrder, refund.PayPalRefundId, order.Id);
            }
        }

        var matchedTransactionIds = new Dictionary<int, List<string>>();
        var transactionItems = new List<PayPalTransactionReportItem>();
        foreach (var transaction in transactions)
        {
            int? matchedOrderId = null;
            foreach (var candidate in new[] { transaction.TransactionId, transaction.ReferenceId, transaction.InvoiceId, transaction.CustomField })
            {
                if (!string.IsNullOrWhiteSpace(candidate) && tokenToOrder.TryGetValue(candidate!, out var orderId))
                {
                    matchedOrderId = orderId;
                    break;
                }
            }
            if (matchedOrderId.HasValue)
            {
                if (!matchedTransactionIds.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedTransactionIds[matchedOrderId.Value] = list;
                }
                if (!list.Contains(transaction.TransactionId))
                {
                    list.Add(transaction.TransactionId);
                }
            }

            transactionItems.Add(new PayPalTransactionReportItem(
                transaction.TransactionId,
                transaction.Status,
                transaction.EventCode,
                transaction.Amount,
                transaction.Currency,
                transaction.FeeAmount,
                transaction.InitiationDate,
                transaction.InvoiceId,
                transaction.CustomField,
                transaction.ReferenceId,
                transaction.ReferenceIdType,
                matchedOrderId));
        }

        var eshopOrderItems = new List<EshopOrderReportItem>();
        foreach (var order in orders)
        {
            paymentMap.TryGetValue(order.Id, out var payment);
            var refundIds = payment?.Refunds.Select(r => r.PayPalRefundId).ToList() ?? new List<string>();
            var matched = matchedTransactionIds.TryGetValue(order.Id, out var ids) ? ids : new List<string>();
            eshopOrderItems.Add(new EshopOrderReportItem(
                order.Id,
                order.OrderDate,
                order.Status.ToString(),
                payment?.Status.ToString() ?? PaymentStatus.AwaitingPayment.ToString(),
                payment?.Amount ?? order.Total(),
                payment?.Currency ?? Currency,
                payment?.PayPalOrderId,
                payment?.AuthorizationId,
                payment?.CaptureId,
                refundIds,
                matched));
        }

        var unmatchedPaypal = transactionItems.Where(t => !t.MatchedOrderId.HasValue).ToList();
        var unmatchedEshop = eshopOrderItems.Where(o => o.MatchedTransactionIds.Count == 0).ToList();
        var matchedCount = transactionItems.Count(t => t.MatchedOrderId.HasValue);

        return new ReconciliationReport(
            fromUtc,
            toUtc,
            transactionItems,
            eshopOrderItems,
            unmatchedPaypal,
            unmatchedEshop,
            new ReconciliationSummary(
                transactionItems.Count,
                eshopOrderItems.Count,
                matchedCount,
                unmatchedPaypal.Count,
                unmatchedEshop.Count));
    }

    private async Task RenewAuthorizationAsync(Order order, PaymentRecord payment, CancellationToken cancellationToken)
    {
        var oldAuthorizationId = payment.AuthorizationId;
        try
        {
            var renewed = await _payPalClient.ReauthorizeAsync(
                oldAuthorizationId!,
                payment.Amount,
                payment.Currency,
                $"eshop-reauth-{payment.InvoiceId}",
                cancellationToken);
            payment.SetAuthorization(renewed.Id, renewed.Status, renewed.ExpirationTime);
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Renewed authorization for order {OrderId} from {OldAuthorizationId} to {NewAuthorizationId}", order.Id, oldAuthorizationId, renewed.Id);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                422,
                "AUTHORIZATION_NOT_RENEWABLE",
                $"PayPal authorization {oldAuthorizationId} for order {order.Id} is stale and PayPal refused to renew it ({ex.Message}). The payment cannot be captured with this authorization; cancel order {order.Id} and ask the shopper to place and pay for a new order.");
        }
    }

    private async Task<Order> LoadOrderAsync(int orderId, string? buyerId, CancellationToken cancellationToken)
    {
        var query = _context.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.Id == orderId);
        if (buyerId is not null)
        {
            query = query.Where(o => o.BuyerId == buyerId);
        }
        var order = await query.FirstOrDefaultAsync(cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }
        return order;
    }

    private async Task<PaymentRecord> LoadPaymentAsync(int orderId, CancellationToken cancellationToken)
    {
        var payment = await _context.Payments
            .Include(p => p.Refunds)
            .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (payment is null)
        {
            var order = await _context.Orders.FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
            }
            payment = new PaymentRecord(order.Id, order.BuyerId, order.Total(), Currency, $"ES-{order.Id}-{Guid.NewGuid():N}");
            _context.Payments.Add(payment);
            await _context.SaveChangesAsync(cancellationToken);
        }
        return payment;
    }

    private static OrderDto MapOrder(Order order, PaymentRecord payment)
    {
        var refundable = payment.RefundableAmount();
        return new OrderDto(
            order.Id,
            order.Status.ToString(),
            payment.Status.ToString(),
            order.OrderDate,
            payment.Amount,
            payment.Currency,
            payment.PayPalOrderId,
            payment.AuthorizationId,
            payment.AuthorizationStatus,
            payment.AuthorizationExpiresAt,
            payment.CaptureId,
            payment.CaptureStatus,
            payment.CapturedAmount,
            payment.PayPalFee,
            payment.NetAmount,
            payment.RefundedAmount,
            refundable,
            payment.LastError,
            order.OrderItems.Select(i => new OrderItemDto(
                i.ItemOrdered.CatalogItemId,
                i.ItemOrdered.ProductName,
                i.UnitPrice,
                i.Units)).ToList(),
            payment.Refunds.Select(r => new RefundDto(
                r.PayPalRefundId,
                r.Amount,
                payment.Currency,
                r.Status,
                r.IdempotencyKey,
                r.Note,
                r.CreatedAt)).ToList());
    }

    private static RefundResultDto MapRefund(RefundRecord refund, int orderId, PaymentRecord payment)
    {
        return new RefundResultDto(
            refund.PayPalRefundId,
            orderId,
            refund.Amount,
            payment.Currency,
            refund.Status,
            refund.IdempotencyKey,
            payment.Status.ToString(),
            payment.RefundedAmount,
            payment.RefundableAmount());
    }

    private static SavedPaymentMethodDto MapSavedPaymentMethod(SavedPaymentMethod method)
    {
        return new SavedPaymentMethodDto(
            method.Id,
            method.Brand,
            method.Last4,
            method.Expiry,
            method.CardholderName,
            method.Label,
            method.CreatedAt);
    }

    private static PayPalCardInput ToPayPalCardInput(CardInput card, Order? order)
    {
        PayPalAddressInput? address = null;
        if (card.BillingAddress is not null)
        {
            address = new PayPalAddressInput(
                card.BillingAddress.Line1,
                card.BillingAddress.Line2,
                card.BillingAddress.City,
                card.BillingAddress.State,
                card.BillingAddress.PostalCode,
                card.BillingAddress.CountryCode);
        }
        else if (order is not null)
        {
            address = new PayPalAddressInput(
                order.ShipToAddress.Street,
                null,
                order.ShipToAddress.City,
                order.ShipToAddress.State,
                order.ShipToAddress.ZipCode,
                order.ShipToAddress.Country);
        }

        return new PayPalCardInput(
            card.Name,
            card.Number,
            card.Expiry,
            card.SecurityCode,
            address);
    }

    private static string? ValidateCard(CardInput? card)
    {
        if (card is null)
        {
            return "Card details are required.";
        }
        if (string.IsNullOrWhiteSpace(card.Name))
        {
            return "Cardholder name is required.";
        }
        var digits = new string(card.Number.Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            return "Card number must contain 13 to 19 digits.";
        }
        if (string.IsNullOrWhiteSpace(card.Expiry))
        {
            return "Card expiry is required.";
        }
        if (string.IsNullOrWhiteSpace(card.SecurityCode) || card.SecurityCode.Length < 3 || card.SecurityCode.Length > 4 || !card.SecurityCode.All(char.IsDigit))
        {
            return "Card security code must be 3 or 4 digits.";
        }
        return null;
    }

    private static string Last4(string number)
    {
        var digits = new string(number.Where(char.IsDigit).ToArray());
        return digits.Length <= 4 ? digits : digits[^4..];
    }

    private static string NormalizeExpiry(string expiry)
    {
        var value = expiry.Trim();
        if (value.Length == 7 && value[4] == '-')
        {
            return value;
        }
        var parts = value.Split(new[] { '/', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var first) && int.TryParse(parts[1], out var second))
        {
            if (first > 12)
            {
                return $"{first:D4}-{second:D2}";
            }
            var year = second < 100 ? 2000 + second : second;
            return $"{year:D4}-{first:D2}";
        }
        return value;
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        var combined = $"{ex.Name} {ex.Message} {string.Join(" ", ex.Issues)}";
        return combined.Contains("EXPIR", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("VOID", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("STALE", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("REAUTHOR", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var combined = $"{ex.Name} {ex.Message} {string.Join(" ", ex.Issues)}";
        return combined.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("already voided", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddToken(Dictionary<string, int> map, string? token, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            map[token!] = orderId;
        }
    }
}


