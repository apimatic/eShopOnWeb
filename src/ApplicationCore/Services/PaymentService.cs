using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class PaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<OrderRefund> _refundRepository;
    private readonly IRepository<SavedPaymentMethod> _paymentMethodRepository;
    private readonly IRepository<CatalogItem> _catalogItemRepository;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalSettings _settings;

    public PaymentService(
        IRepository<Order> orderRepository,
        IRepository<OrderRefund> refundRepository,
        IRepository<SavedPaymentMethod> paymentMethodRepository,
        IRepository<CatalogItem> catalogItemRepository,
        IPayPalClient payPalClient,
        PayPalSettings settings)
    {
        _orderRepository = orderRepository;
        _refundRepository = refundRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _catalogItemRepository = catalogItemRepository;
        _payPalClient = payPalClient;
        _settings = settings;
    }

    private string Currency => string.IsNullOrWhiteSpace(_settings.Currency)
        ? throw new InvalidOperationException("PayPal:Currency is not configured.")
        : _settings.Currency;

    public async Task<Order> CreateOrderAsync(string shopperId, IReadOnlyList<OrderLineRequest> lines, Address? shippingAddress)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentValidationException("A signed-in shopper is required.");
        }
        if (lines == null || lines.Count == 0)
        {
            throw new PaymentValidationException("At least one order item is required.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in lines)
        {
            if (line.CatalogItemId <= 0)
            {
                throw new PaymentValidationException("Each order item must have a valid catalogItemId.");
            }
            if (line.Quantity <= 0)
            {
                throw new PaymentValidationException("Each order item quantity must be greater than zero.");
            }

            var catalogItem = await _catalogItemRepository.GetByIdAsync(line.CatalogItemId);
            if (catalogItem == null)
            {
                throw new PaymentValidationException($"Catalog item {line.CatalogItemId} was not found.");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var address = shippingAddress ?? new Address("1 Main St", "San Jose", "CA", "US", "95131");
        var order = new Order(shopperId, address, orderItems);
        order.SetCurrency(Currency);

        return await _orderRepository.AddAsync(order);
    }

    public async Task<PayOrderResult> PayOrderAsync(string shopperId, int orderId, PayOrderData data)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync();
        try
        {
            var order = await GetOwnedOrderAsync(shopperId, orderId);

            if (order.PaymentStatus == OrderPaymentStatus.Authorized ||
                order.PaymentStatus == OrderPaymentStatus.Captured ||
                order.PaymentStatus == OrderPaymentStatus.PartiallyRefunded ||
                order.PaymentStatus == OrderPaymentStatus.Refunded)
            {
                return new PayOrderResult(order, null, null, true);
            }

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled ||
                order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled)
            {
                throw new PaymentConflictException($"Order {orderId} is cancelled and cannot be paid.");
            }

            var amount = order.Total();
            var currency = string.IsNullOrWhiteSpace(order.Currency) ? Currency : order.Currency;
            if (amount <= 0)
            {
                throw new PaymentValidationException($"Order {orderId} has a non-positive total and cannot be paid.");
            }

            var invoiceId = $"eshop-{order.Id}-{Guid.NewGuid():N}";
            PayPalAuthorizationResult result;
            try
            {
                if (data.PaymentMethodId.HasValue)
                {
                    var methods = await _paymentMethodRepository.ListAsync(new SavedPaymentMethodByIdAndShopperSpec(data.PaymentMethodId.Value, shopperId));
                    var method = methods.FirstOrDefault();
                    if (method == null)
                    {
                        throw new PaymentNotFoundException($"Saved payment method {data.PaymentMethodId.Value} was not found.");
                    }

                    result = await _payPalClient.AuthorizeWithVaultAsync(
                        method.PayPalPaymentTokenId,
                        amount,
                        currency,
                        $"order-{order.Id}",
                        invoiceId,
                        invoiceId,
                        BuildRequestId($"eshop-pay-{order.Id}", Guid.NewGuid().ToString("N")));
                }
                else if (data.Card != null)
                {
                    result = await _payPalClient.AuthorizeWithCardAsync(
                        data.Card,
                        amount,
                        currency,
                        $"order-{order.Id}",
                        invoiceId,
                        invoiceId,
                        BuildRequestId($"eshop-pay-{order.Id}", Guid.NewGuid().ToString("N")));
                }
                else
                {
                    throw new PaymentValidationException("Provide card details or a saved paymentMethodId.");
                }
            }
            catch (PayPalApiException ex) when (PayPalErrorClassifier.RequiresPayerAction(ex))
            {
                throw new PaymentChallengeRequiredException("PayPal requires the shopper to approve this card payment in a browser (3DS/SCA challenge). Headless payment cannot complete.");
            }

            if (result.RequiresPayerAction)
            {
                throw new PaymentChallengeRequiredException("PayPal requires the shopper to approve this card payment in a browser (3DS/SCA challenge). Headless payment cannot complete.");
            }
            if (string.IsNullOrWhiteSpace(result.AuthorizationId))
            {
                throw new PaymentConflictException($"PayPal did not return an authorization for order {orderId} (order status: {result.OrderStatus ?? "unknown"}).");
            }

            order.MarkAuthorized(
                result.PayPalOrderId,
                invoiceId,
                result.AuthorizationId,
                string.IsNullOrWhiteSpace(result.AuthorizationStatus) ? "CREATED" : result.AuthorizationStatus,
                result.ExpirationTime,
                DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order);

            return new PayOrderResult(order, result.CardBrand, result.CardLast4, false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<FulfilOrderResult> FulfilOrderAsync(int orderId)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync();
        try
        {
            var order = await GetOrderAsync(orderId);

            if (order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled ||
                order.PaymentStatus == OrderPaymentStatus.Captured ||
                order.PaymentStatus == OrderPaymentStatus.PartiallyRefunded ||
                order.PaymentStatus == OrderPaymentStatus.Refunded)
            {
                return new FulfilOrderResult(order, true);
            }

            if (order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled ||
                order.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                throw new PaymentConflictException($"Order {orderId} is cancelled and cannot be fulfilled.");
            }

            if (order.PaymentStatus != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                throw new PaymentConflictException($"Order {orderId} has not been paid/authorized yet. Pay the order before fulfilling it.");
            }

            var amount = order.Total();
            var currency = string.IsNullOrWhiteSpace(order.Currency) ? Currency : order.Currency;
            var authorizationId = order.PayPalAuthorizationId!;
            var now = DateTimeOffset.UtcNow;

            PayPalAuthorizationDetails authorization;
            try
            {
                authorization = await _payPalClient.GetAuthorizationAsync(authorizationId);
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentConflictException($"Could not read the PayPal authorization for order {orderId}: {ex.Message}. The authorization may have expired or been voided; cancel the order and have the shopper pay again.");
            }

            if (authorization.Status == "VOIDED" || authorization.Status == "DENIED")
            {
                throw new PaymentConflictException($"The PayPal authorization for order {orderId} is {authorization.Status} and can no longer be captured. Cancel the order and have the shopper pay again.");
            }

            var pastExpiration = authorization.ExpirationTime.HasValue && authorization.ExpirationTime.Value <= now;
            var pastHonorPeriod = order.AuthorizedAt.HasValue && now - order.AuthorizedAt.Value > TimeSpan.FromDays(3);
            var pastRenewalWindow = order.AuthorizedAt.HasValue && now - order.AuthorizedAt.Value > TimeSpan.FromDays(30);
            var needsRenewal = pastExpiration || pastHonorPeriod;

            if (needsRenewal)
            {
                if (pastExpiration || pastRenewalWindow || authorization.Status != "CREATED")
                {
                    throw new PaymentConflictException($"The PayPal authorization for order {orderId} has expired and can no longer be renewed (PayPal status: {authorization.Status}). Cancel the order and have the shopper pay again.");
                }

                try
                {
                    var renewed = await _payPalClient.ReauthorizeAsync(
                        authorizationId,
                        amount,
                        currency,
                        BuildRequestId($"eshop-reauth-{order.Id}", Guid.NewGuid().ToString("N")));
                    if (!string.IsNullOrWhiteSpace(renewed.Id))
                    {
                        authorizationId = renewed.Id;
                    }
                    order.MarkAuthorizationRenewed(
                        string.IsNullOrWhiteSpace(renewed.Id) ? authorizationId : renewed.Id,
                        string.IsNullOrWhiteSpace(renewed.Status) ? "CREATED" : renewed.Status,
                        renewed.ExpirationTime ?? authorization.ExpirationTime,
                        now);
                    await _orderRepository.UpdateAsync(order);
                }
                catch (PayPalApiException ex)
                {
                    throw new PaymentConflictException($"The PayPal authorization for order {orderId} is stale and could not be renewed: {ex.Message}. Cancel the order and have the shopper pay again.");
                }
            }

            PayPalCaptureResult capture;
            var captureAttempt = 0;
            while (true)
            {
                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(
                        authorizationId,
                        amount,
                        currency,
                        captureAttempt == 0
                            ? BuildRequestId($"eshop-capture-{order.Id}-{authorizationId}", null)
                            : BuildRequestId($"eshop-capture-{order.Id}-{authorizationId}", Guid.NewGuid().ToString("N")));
                    break;
                }
                catch (PayPalApiException ex) when (captureAttempt == 0 && PayPalErrorClassifier.IsExpiredAuthorization(ex))
                {
                    captureAttempt++;
                    try
                    {
                        var renewed = await _payPalClient.ReauthorizeAsync(
                            authorizationId,
                            amount,
                            currency,
                            BuildRequestId($"eshop-reauth-{order.Id}", Guid.NewGuid().ToString("N")));
                        if (!string.IsNullOrWhiteSpace(renewed.Id))
                        {
                            authorizationId = renewed.Id;
                        }
                        order.MarkAuthorizationRenewed(
                            string.IsNullOrWhiteSpace(renewed.Id) ? authorizationId : renewed.Id,
                            string.IsNullOrWhiteSpace(renewed.Status) ? "CREATED" : renewed.Status,
                            renewed.ExpirationTime ?? authorization.ExpirationTime,
                            DateTimeOffset.UtcNow);
                        await _orderRepository.UpdateAsync(order);
                    }
                    catch (PayPalApiException reauthEx)
                    {
                        throw new PaymentConflictException($"The PayPal authorization for order {orderId} has expired and could not be renewed: {reauthEx.Message}. Cancel the order and have the shopper pay again.");
                    }
                }
                catch (PayPalApiException ex) when (PayPalErrorClassifier.RequiresPayerAction(ex))
                {
                    throw new PaymentChallengeRequiredException("PayPal requires additional shopper approval before this payment can be captured. Headless capture cannot complete.");
                }
            }

            if (string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentConflictException($"PayPal capture for order {orderId} ended with status {capture.Status}.");
            }

            order.MarkCaptured(
                capture.Id,
                capture.Status,
                capture.Amount > 0 ? capture.Amount : amount,
                capture.Fee,
                capture.NetAmount,
                DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order);

            return new FulfilOrderResult(order, false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync();
        try
        {
            var order = await GetOrderAsync(orderId);

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled ||
                order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled)
            {
                return order;
            }

            if (order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled ||
                order.PaymentStatus == OrderPaymentStatus.Captured ||
                order.PaymentStatus == OrderPaymentStatus.PartiallyRefunded ||
                order.PaymentStatus == OrderPaymentStatus.Refunded)
            {
                throw new PaymentConflictException($"Order {orderId} has already been fulfilled/captured and cannot be cancelled. Use the refunds endpoint instead.");
            }

            if (order.PaymentStatus == OrderPaymentStatus.Authorized && !string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(
                        order.PayPalAuthorizationId,
                        BuildRequestId($"eshop-void-{order.Id}-{order.PayPalAuthorizationId}", null));
                }
                catch (PayPalApiException ex)
                {
                    try
                    {
                        var authorization = await _payPalClient.GetAuthorizationAsync(order.PayPalAuthorizationId);
                        if (!string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new PaymentConflictException($"Could not void the PayPal authorization for order {orderId}: {ex.Message}");
                        }
                    }
                    catch (PayPalApiException)
                    {
                        throw new PaymentConflictException($"Could not void the PayPal authorization for order {orderId}: {ex.Message}");
                    }
                }
            }

            order.MarkCancelled(DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order);
            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderRefund> RefundOrderAsync(string shopperId, int orderId, decimal? requestedAmount, string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentValidationException("An idempotency key is required for refunds.");
        }

        var gate = GetOrderLock(orderId);
        await gate.WaitAsync();
        try
        {
            var order = await GetOwnedOrderAsync(shopperId, orderId);

            var existing = order.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing != null)
            {
                return existing;
            }

            if (string.IsNullOrWhiteSpace(order.PayPalCaptureId) || !order.CapturedAmount.HasValue)
            {
                if (order.PaymentStatus == OrderPaymentStatus.Authorized)
                {
                    throw new PaymentConflictException($"Order {orderId} has not been captured yet. Cancel the authorization instead of refunding.");
                }
                throw new PaymentConflictException($"Order {orderId} has no captured payment to refund.");
            }

            if (order.PaymentStatus != OrderPaymentStatus.Captured &&
                order.PaymentStatus != OrderPaymentStatus.PartiallyRefunded &&
                order.PaymentStatus != OrderPaymentStatus.Refunded)
            {
                throw new PaymentConflictException($"Order {orderId} is in state {order.PaymentStatus} and cannot be refunded.");
            }

            var captured = order.CapturedAmount.Value;
            var alreadyRefunded = order.RefundedAmount;
            var remaining = captured - alreadyRefunded;
            if (remaining <= 0)
            {
                throw new PaymentConflictException($"Order {orderId} has already been fully refunded.");
            }

            var refundAmount = requestedAmount ?? remaining;
            if (refundAmount <= 0)
            {
                throw new PaymentValidationException("Refund amount must be greater than zero.");
            }
            if (refundAmount > remaining + 0.0000001m)
            {
                throw new PaymentConflictException($"Refund amount {refundAmount:0.00} exceeds the remaining refundable amount {remaining:0.00} for order {orderId}.");
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? Currency : order.Currency;
            var payPalRequestId = BuildRequestId($"eshop-refund-{order.PayPalCaptureId}", idempotencyKey);

            PayPalRefundResult refundResult;
            try
            {
                refundResult = await _payPalClient.RefundCaptureAsync(
                    order.PayPalCaptureId,
                    refundAmount,
                    currency,
                    payPalRequestId,
                    null);
            }
            catch (PayPalApiException ex) when (PayPalErrorClassifier.RequiresPayerAction(ex))
            {
                throw new PaymentChallengeRequiredException("PayPal requires additional shopper approval before this refund can complete. Headless refund cannot complete.");
            }

            var refund = new OrderRefund(
                order.Id,
                refundResult.Id,
                refundResult.Amount > 0 ? refundResult.Amount : refundAmount,
                string.IsNullOrWhiteSpace(refundResult.Currency) ? currency : refundResult.Currency,
                string.IsNullOrWhiteSpace(refundResult.Status) ? "COMPLETED" : refundResult.Status,
                idempotencyKey);

            order.AddRefund(refund);
            await _refundRepository.AddAsync(refund);
            await _orderRepository.UpdateAsync(order);
            return refund;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Order>> GetMyOrdersAsync(string shopperId)
    {
        var orders = await _orderRepository.ListAsync(new OrdersByBuyerWithDetailsSpec(shopperId));
        return orders.OrderByDescending(o => o.OrderDate).ToList();
    }

    public async Task<IReadOnlyList<SavedPaymentMethod>> GetPaymentMethodsAsync(string shopperId)
    {
        var methods = await _paymentMethodRepository.ListAsync(new SavedPaymentMethodsByShopperSpec(shopperId));
        return methods.OrderByDescending(m => m.CreatedAt).ToList();
    }

    public async Task<SavedPaymentMethod> SavePaymentMethodAsync(string shopperId, CardDetails card)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentValidationException("A signed-in shopper is required.");
        }
        if (string.IsNullOrWhiteSpace(card.Number) || string.IsNullOrWhiteSpace(card.Expiry))
        {
            throw new PaymentValidationException("Card number and expiry are required.");
        }

        var merchantCustomerId = BuildMerchantCustomerId(shopperId);

        PayPalTokenResult setup;
        try
        {
            setup = await _payPalClient.CreateSetupTokenAsync(
                merchantCustomerId,
                card,
                BuildRequestId("eshop-setup", Guid.NewGuid().ToString("N")));
        }
        catch (PayPalApiException ex) when (PayPalErrorClassifier.RequiresPayerAction(ex))
        {
            throw new PaymentChallengeRequiredException("Saving this card requires the shopper to approve it in a browser (3DS/SCA challenge). Headless card vaulting cannot complete.");
        }

        if (setup.RequiresPayerAction ||
            string.Equals(setup.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentChallengeRequiredException("Saving this card requires the shopper to approve it in a browser (3DS/SCA challenge). Headless card vaulting cannot complete.");
        }
        if (string.IsNullOrWhiteSpace(setup.Id))
        {
            throw new PaymentConflictException("PayPal did not return a setup token for the card.");
        }

        PayPalTokenResult token;
        try
        {
            token = await _payPalClient.CreatePaymentTokenAsync(
                merchantCustomerId,
                setup.Id,
                BuildRequestId("eshop-vault", Guid.NewGuid().ToString("N")));
        }
        catch (PayPalApiException ex) when (PayPalErrorClassifier.RequiresPayerAction(ex))
        {
            throw new PaymentChallengeRequiredException("Saving this card requires the shopper to approve it in a browser (3DS/SCA challenge). Headless card vaulting cannot complete.");
        }

        if (string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentConflictException("PayPal did not return a payment token for the card.");
        }

        var saved = new SavedPaymentMethod(
            shopperId,
            token.Id,
            token.Brand ?? setup.Brand ?? "UNKNOWN",
            token.LastDigits ?? setup.LastDigits ?? string.Empty,
            token.Expiry ?? setup.Expiry,
            token.CardholderName ?? setup.CardholderName ?? card.CardholderName);

        return await _paymentMethodRepository.AddAsync(saved);
    }

    public async Task DeletePaymentMethodAsync(string shopperId, int paymentMethodId)
    {
        var methods = await _paymentMethodRepository.ListAsync(new SavedPaymentMethodByIdAndShopperSpec(paymentMethodId, shopperId));
        var method = methods.FirstOrDefault();
        if (method == null)
        {
            throw new PaymentNotFoundException($"Saved payment method {paymentMethodId} was not found.");
        }

        await _payPalClient.DeletePaymentTokenAsync(method.PayPalPaymentTokenId);
        await _paymentMethodRepository.DeleteAsync(method);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from)
        {
            throw new PaymentValidationException("The reconciliation 'to' date-time must be after the 'from' date-time.");
        }

        var search = await _payPalClient.SearchTransactionsAsync(from, to);
        var allOrders = await _orderRepository.ListAsync(new AllOrdersWithDetailsSpec());
        var ordersInRange = allOrders
            .Where(o => IsOrderInRange(o, from, to))
            .OrderBy(o => o.Id)
            .ToList();

        var matchedOrderIds = new HashSet<int>();
        var matchedRefundIds = new HashSet<string>(StringComparer.Ordinal);
        var transactionLines = new List<ReconciliationTransactionLine>();

        foreach (var transaction in search.Transactions)
        {
            var match = FindOrderMatch(transaction, ordersInRange);
            if (match.Order != null)
            {
                matchedOrderIds.Add(match.Order.Id);
                if (!string.IsNullOrWhiteSpace(match.RefundId))
                {
                    matchedRefundIds.Add(match.RefundId);
                }
            }

            transactionLines.Add(new ReconciliationTransactionLine(
                transaction,
                match.Order?.Id,
                match.RefundId,
                match.Reason));
        }

        var orderLines = ordersInRange
            .Select(o => new ReconciliationOrderLine(
                o.Id,
                o.BuyerId,
                o.OrderDate,
                o.Total(),
                o.Currency,
                o.PaymentStatus.ToString(),
                o.FulfillmentStatus.ToString(),
                o.PayPalOrderId,
                o.PayPalAuthorizationId,
                o.PayPalCaptureId,
                o.CapturedAmount,
                o.RefundedAmount,
                matchedOrderIds.Contains(o.Id)))
            .ToList();

        var paypalOnly = transactionLines.Where(t => !t.MatchedOrderId.HasValue).ToList();
        var eshopOnly = orderLines
            .Where(o => !o.MatchedInPayPal &&
                        (o.PaymentStatus == OrderPaymentStatus.Authorized.ToString() ||
                         o.PaymentStatus == OrderPaymentStatus.Captured.ToString() ||
                         o.PaymentStatus == OrderPaymentStatus.PartiallyRefunded.ToString() ||
                         o.PaymentStatus == OrderPaymentStatus.Refunded.ToString()))
            .ToList();

        return new ReconciliationReport(
            from,
            to,
            search.ReportedTotalItems,
            transactionLines,
            orderLines,
            paypalOnly,
            eshopOnly);
    }

    private static bool IsOrderInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        static bool InRange(DateTimeOffset? value, DateTimeOffset start, DateTimeOffset end) =>
            value.HasValue && value.Value >= start && value.Value <= end;

        return InRange(order.OrderDate, from, to) ||
               InRange(order.AuthorizedAt, from, to) ||
               InRange(order.FulfilledAt, from, to) ||
               InRange(order.CancelledAt, from, to) ||
               order.Refunds.Any(r => InRange(r.CreatedAt, from, to));
    }

    private static (Order? Order, string? RefundId, string Reason) FindOrderMatch(PayPalTransaction transaction, IReadOnlyList<Order> orders)
    {
        var candidateIds = new List<string>();
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                candidateIds.Add(value!);
            }
        }
        Add(transaction.TransactionId);
        Add(transaction.PayPalReferenceId);
        Add(transaction.InvoiceId);
        Add(transaction.CustomField);

        foreach (var order in orders)
        {
            var refund = order.Refunds.FirstOrDefault(r =>
                candidateIds.Contains(r.PayPalRefundId, StringComparer.Ordinal));
            if (refund != null)
            {
                return (order, refund.PayPalRefundId, "Matched refundId");
            }

            if (candidateIds.Contains(order.PayPalCaptureId ?? string.Empty, StringComparer.Ordinal))
            {
                return (order, null, "Matched captureId");
            }
            if (candidateIds.Contains(order.PayPalAuthorizationId ?? string.Empty, StringComparer.Ordinal))
            {
                return (order, null, "Matched authorizationId");
            }
            if (candidateIds.Contains(order.PayPalOrderId ?? string.Empty, StringComparer.Ordinal))
            {
                return (order, null, "Matched paypalOrderId");
            }
            if (!string.IsNullOrWhiteSpace(order.PayPalInvoiceId) &&
                (string.Equals(transaction.CustomField, order.PayPalInvoiceId, StringComparison.Ordinal) ||
                 string.Equals(transaction.InvoiceId, order.PayPalInvoiceId, StringComparison.Ordinal)))
            {
                return (order, null, "Matched order reference");
            }
        }

        return (null, null, "No matching eShop order");
    }

    private async Task<Order> GetOrderAsync(int orderId)
    {
        var orders = await _orderRepository.ListAsync(new OrderWithDetailsByIdSpec(orderId));
        var order = orders.FirstOrDefault();
        if (order == null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }
        return order;
    }

    private async Task<Order> GetOwnedOrderAsync(string shopperId, int orderId)
    {
        var order = await GetOrderAsync(orderId);
        if (!string.Equals(order.BuyerId, shopperId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }
        return order;
    }

    private static SemaphoreSlim GetOrderLock(int orderId)
    {
        return OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
    }

    private static string BuildRequestId(string prefix, string? suffix)
    {
        var value = string.IsNullOrWhiteSpace(suffix) ? prefix : $"{prefix}-{suffix}";
        if (value.Length <= 108)
        {
            return value;
        }
        using var sha = SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return $"{prefix[..Math.Min(prefix.Length, 40)]}-{hash[..32]}";
    }

    private static string BuildMerchantCustomerId(string shopperId)
    {
        using var sha = SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(shopperId))).ToLowerInvariant();
        return $"eshop-{hash[..40]}";
    }
}
