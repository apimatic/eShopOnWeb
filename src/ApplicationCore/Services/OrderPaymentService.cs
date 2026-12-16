using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class OrderPaymentService : IOrderPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly SemaphoreSlim PaymentMethodLock = new(1, 1);

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<OrderRefund> _refundRepository;
    private readonly IRepository<CatalogItem> _catalogItemRepository;
    private readonly IRepository<PaymentMethod> _paymentMethodRepository;
    private readonly IPayPalClient _payPalClient;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalSettings _settings;
    private readonly IAppLogger<OrderPaymentService> _logger;

    public OrderPaymentService(
        IRepository<Order> orderRepository,
        IRepository<OrderRefund> refundRepository,
        IRepository<CatalogItem> catalogItemRepository,
        IRepository<PaymentMethod> paymentMethodRepository,
        IPayPalClient payPalClient,
        IUriComposer uriComposer,
        PayPalSettings settings,
        IAppLogger<OrderPaymentService> logger)
    {
        _orderRepository = orderRepository;
        _refundRepository = refundRepository;
        _catalogItemRepository = catalogItemRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _payPalClient = payPalClient;
        _uriComposer = uriComposer;
        _settings = settings;
        _logger = logger;
    }

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItem> items,
        Address? shippingAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "The caller identity is missing from the token.");
        }

        if (items is null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one catalog item is required.");
        }

        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "Each item must have a valid catalogItemId.");
            }

            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "Each item quantity must be greater than zero.");
            }
        }

        var itemIds = items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalogItems = await _catalogItemRepository.ListAsync(new CatalogItemsSpecification(itemIds), cancellationToken);
        var catalogItemsById = catalogItems.ToDictionary(c => c.Id);

        var orderItems = new List<OrderItem>();
        foreach (var requested in items)
        {
            if (!catalogItemsById.TryGetValue(requested.CatalogItemId, out var catalogItem))
            {
                throw new PaymentOperationException(404, $"Catalog item {requested.CatalogItemId} was not found.");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var orderedItem = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(orderedItem, catalogItem.Price, requested.Quantity));
        }

        var address = shippingAddress ?? new Address("Not provided", "Not provided", "Not provided", "US", "00000");
        var order = new Order(buyerId, address, orderItems);
        if (!string.IsNullOrWhiteSpace(_settings.Currency))
        {
            order.SetPaymentCurrency(_settings.Currency.Trim().ToUpperInvariant());
        }

        await _orderRepository.AddAsync(order, cancellationToken);
        return order;
    }

    public async Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken)
    {
        var orderLock = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.PaymentStatus is OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
            {
                return order;
            }

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "A cancelled order cannot be paid.");
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled)
            {
                throw new PaymentOperationException(409, "A fulfilled order cannot be paid again.");
            }

            string? vaultId = null;
            PayPalCardDetails? card = command.Card;
            if (command.PaymentMethodId.HasValue)
            {
                var savedCard = await _paymentMethodRepository.FirstOrDefaultAsync(
                    new PaymentMethodByIdAndBuyerSpec(command.PaymentMethodId.Value, buyerId), cancellationToken);
                if (savedCard is null)
                {
                    throw new PaymentOperationException(404, "Saved payment method not found.");
                }

                if (string.IsNullOrWhiteSpace(savedCard.CardId))
                {
                    throw new PaymentOperationException(409, "Saved payment method cannot be used for payment.");
                }

                vaultId = savedCard.CardId;
                card = null;
            }
            else
            {
                ValidateCard(card);
                card = NormalizeCard(card!);
            }

            var currency = GetCurrency();
            var amount = RoundMoney(order.Total());
            if (amount <= 0m)
            {
                throw new PaymentOperationException(422, "Order total must be greater than zero.");
            }

            var attemptKey = order.PaymentAttemptKey;
            if (string.IsNullOrWhiteSpace(attemptKey))
            {
                attemptKey = Guid.NewGuid().ToString("N");
                order.SetPaymentAttempt(attemptKey);
                await _orderRepository.UpdateAsync(order, cancellationToken);
            }

            var createRequestId = BuildRequestId($"eshop-create-{orderId}-{attemptKey}");
            var authorizeRequestId = BuildRequestId($"eshop-auth-{orderId}-{attemptKey}");

            try
            {
                var authorization = await _payPalClient.AuthorizeCardPaymentAsync(
                    orderId,
                    amount,
                    currency,
                    card,
                    vaultId,
                    createRequestId,
                    authorizeRequestId,
                    cancellationToken);

                if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
                {
                    throw new PaymentOperationException(502, "PayPal did not return an authorization id.");
                }

                order.MarkAuthorized(
                    authorization.PayPalOrderId,
                    authorization.AuthorizationId,
                    authorization.Status,
                    authorization.ExpirationTime,
                    string.IsNullOrWhiteSpace(authorization.Currency) ? currency : authorization.Currency,
                    DateTimeOffset.UtcNow);
                await _orderRepository.UpdateAsync(order, cancellationToken);
                _logger.LogInformation("Order {OrderId} authorized with PayPal authorization {AuthorizationId}.", orderId, authorization.AuthorizationId);
                return order;
            }
            catch (PayPalChallengeRequiredException ex)
            {
                order.ClearPaymentAttempt();
                await _orderRepository.UpdateAsync(order, cancellationToken);
                throw new PaymentOperationException(422, ex.Message);
            }
            catch (PayPalApiException ex)
            {
                order.ClearPaymentAttempt();
                await _orderRepository.UpdateAsync(order, cancellationToken);
                _logger.LogWarning("PayPal authorization failed for order {OrderId}: {Message} (debug_id {DebugId}).", orderId, ex.Message, ex.DebugId ?? string.Empty);
                throw new PaymentOperationException(MapPayPalStatus(ex), $"Payment authorization failed: {ex.ToOperatorMessage()}");
            }
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<OrderFulfilmentResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var orderLock = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled)
            {
                return new OrderFulfilmentResult { Order = order, Reauthorized = false };
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled || order.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "A cancelled order cannot be fulfilled.");
            }

            if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment)
            {
                throw new PaymentOperationException(409, "The order has not been authorized for payment. Pay the order before fulfilment.");
            }

            if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                throw new PaymentOperationException(409, "The order has no PayPal authorization to capture.");
            }

            var currency = string.IsNullOrWhiteSpace(order.PaymentCurrency) ? GetCurrency() : order.PaymentCurrency!;
            var amount = RoundMoney(order.Total());
            var now = DateTimeOffset.UtcNow;
            var reauthorized = false;
            string? renewalNote = null;

            var isStale = order.AuthorizationExpiresAt.HasValue &&
                          order.AuthorizationExpiresAt.Value <= now.AddHours(24);
            if (isStale)
            {
                await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
                reauthorized = true;
                renewalNote = "The authorization was stale and was renewed with PayPal before capture.";
            }

            var authorizationId = order.PayPalAuthorizationId!;
            PayPalCaptureResult capture;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    currency,
                    BuildRequestId($"eshop-capture-{orderId}-{authorizationId}"),
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.IndicatesExpiredAuthorization)
            {
                try
                {
                    await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
                    reauthorized = true;
                    renewalNote = "PayPal rejected the stale authorization; it was renewed and captured.";
                    authorizationId = order.PayPalAuthorizationId!;
                }
                catch (PaymentOperationException renewalFailure)
                {
                    throw new PaymentOperationException(409,
                        $"The authorization for order {orderId} is stale and cannot be renewed. Operator action required: cancel the order or collect a new payment; fulfilment cannot proceed. {renewalFailure.Message}");
                }

                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(
                        authorizationId,
                        amount,
                        currency,
                        BuildRequestId($"eshop-capture-{orderId}-{authorizationId}"),
                        cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    throw new PaymentOperationException(MapPayPalStatus(retryEx),
                        $"Capture failed for order {orderId} after renewing the authorization: {retryEx.ToOperatorMessage()}");
                }
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(MapPayPalStatus(ex),
                    $"Capture failed for order {orderId}: {ex.ToOperatorMessage()}");
            }

            if (string.IsNullOrWhiteSpace(capture.CaptureId))
            {
                throw new PaymentOperationException(502, "PayPal did not return a capture id.");
            }

            order.MarkFulfilled(
                capture.CaptureId,
                capture.Status,
                RoundMoney(capture.CapturedAmount > 0 ? capture.CapturedAmount : amount),
                RoundMoney(capture.PayPalFee),
                RoundMoney(capture.NetAmount),
                DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            _logger.LogInformation("Order {OrderId} fulfilled and captured with PayPal capture {CaptureId}.", orderId, capture.CaptureId);

            return new OrderFulfilmentResult
            {
                Order = order,
                Reauthorized = reauthorized,
                RenewalNote = renewalNote
            };
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var orderLock = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                return order;
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled ||
                order.PaymentStatus is OrderPaymentStatus.Captured
                    or OrderPaymentStatus.PartiallyRefunded
                    or OrderPaymentStatus.Refunded)
            {
                throw new PaymentOperationException(409, "The order has already been fulfilled and captured. Use the refunds endpoint instead of cancelling.");
            }

            if (order.PaymentStatus == OrderPaymentStatus.Authorized &&
                !string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(
                        order.PayPalAuthorizationId!,
                        BuildRequestId($"eshop-void-{orderId}-{order.PayPalAuthorizationId}"),
                        cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.StatusCode == 404)
                {
                }
                catch (PayPalApiException ex)
                {
                    throw new PaymentOperationException(MapPayPalStatus(ex),
                        $"Cancel failed for order {orderId}: {ex.ToOperatorMessage()}");
                }
            }

            order.MarkCancelled(DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            _logger.LogInformation("Order {OrderId} cancelled; any PayPal authorization hold was released.", orderId);
            return order;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<RefundOperationResult> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "An idempotencyKey is required for refunds.");
        }

        var orderLock = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            var existingRefunds = await _refundRepository.ListAsync(new OrderRefundsByOrderIdSpec(orderId), cancellationToken);
            var existing = existingRefunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return new RefundOperationResult
                {
                    Order = order,
                    Refund = existing,
                    AlreadyProcessed = true
                };
            }

            if (order.PaymentStatus == OrderPaymentStatus.Refunded)
            {
                throw new PaymentOperationException(409, "The order has already been fully refunded.");
            }

            if (order.PaymentStatus is not OrderPaymentStatus.Captured and not OrderPaymentStatus.PartiallyRefunded)
            {
                throw new PaymentOperationException(409, $"The order has no captured payment to refund (payment status: {order.PaymentStatus}).");
            }

            if (string.IsNullOrWhiteSpace(order.PayPalCaptureId))
            {
                throw new PaymentOperationException(409, "The order has no PayPal capture id to refund.");
            }

            var capturedAmount = RoundMoney(order.CapturedAmount ?? 0m);
            var remaining = RoundMoney(capturedAmount - RoundMoney(order.RefundedAmount));
            if (remaining <= 0m)
            {
                throw new PaymentOperationException(409, "No refundable amount remains for this order.");
            }

            decimal requestedAmount;
            if (amount.HasValue)
            {
                requestedAmount = RoundMoney(amount.Value);
                if (requestedAmount <= 0m)
                {
                    throw new PaymentOperationException(422, "The refund amount must be greater than zero.");
                }

                if (requestedAmount > remaining)
                {
                    throw new PaymentOperationException(422,
                        $"The refund amount {requestedAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)} (captured {capturedAmount.ToString("0.00", CultureInfo.InvariantCulture)}).");
                }
            }
            else
            {
                requestedAmount = remaining;
            }

            var currency = string.IsNullOrWhiteSpace(order.PaymentCurrency) ? GetCurrency() : order.PaymentCurrency!;
            var requestId = BuildRequestId($"eshop-refund-{orderId}-{idempotencyKey}");
            PayPalRefundResult payPalRefund;
            try
            {
                payPalRefund = await _payPalClient.RefundCaptureAsync(
                    order.PayPalCaptureId!,
                    amount.HasValue ? requestedAmount : null,
                    currency,
                    requestId,
                    note,
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(MapPayPalStatus(ex),
                    $"Refund failed for order {orderId}: {ex.ToOperatorMessage()}");
            }

            if (string.IsNullOrWhiteSpace(payPalRefund.RefundId))
            {
                throw new PaymentOperationException(502, "PayPal did not return a refund id.");
            }

            var actualAmount = payPalRefund.Amount > 0m ? RoundMoney(payPalRefund.Amount) : requestedAmount;
            var refundCurrency = string.IsNullOrWhiteSpace(payPalRefund.Currency) ? currency : payPalRefund.Currency;
            var refund = new OrderRefund(orderId, payPalRefund.RefundId, idempotencyKey, actualAmount, refundCurrency, payPalRefund.Status, note);
            await _refundRepository.AddAsync(refund, cancellationToken);

            order.ApplyRefund(actualAmount);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            _logger.LogInformation("Order {OrderId} refunded {Amount} with PayPal refund {RefundId}.", orderId, actualAmount, payPalRefund.RefundId);

            return new RefundOperationResult
            {
                Order = order,
                Refund = refund,
                AlreadyProcessed = false
            };
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<IReadOnlyList<Order>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "The caller identity is missing from the token.");
        }

        return await _orderRepository.ListAsync(new CustomerOrdersWithItemsSpecification(buyerId), cancellationToken);
    }

    public async Task<IReadOnlyList<OrderRefund>> GetRefundsAsync(IReadOnlyCollection<int> orderIds, CancellationToken cancellationToken)
    {
        if (orderIds.Count == 0)
        {
            return Array.Empty<OrderRefund>();
        }

        return await _refundRepository.ListAsync(new OrderRefundsByOrderIdsSpec(orderIds), cancellationToken);
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string buyerId,
        PayPalCardDetails card,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "The caller identity is missing from the token.");
        }

        ValidateCard(card);
        card = NormalizeCard(card);

        await PaymentMethodLock.WaitAsync(cancellationToken);
        try
        {
            PayPalPaymentTokenResult tokenResult;
            try
            {
                tokenResult = await _payPalClient.CreatePaymentTokenAsync(
                    card,
                    BuildRequestId($"eshop-vault-{Guid.NewGuid():N}"),
                    cancellationToken);
            }
            catch (PayPalChallengeRequiredException ex)
            {
                throw new PaymentOperationException(422, ex.Message);
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(MapPayPalStatus(ex),
                    $"Saving the card failed: {ex.ToOperatorMessage()}");
            }

            if (string.IsNullOrWhiteSpace(tokenResult.PaymentTokenId))
            {
                throw new PaymentOperationException(502, "PayPal did not return a payment token id.");
            }

            var last4 = !string.IsNullOrWhiteSpace(tokenResult.Last4)
                ? tokenResult.Last4
                : card.Number.Length >= 4 ? card.Number[^4..] : null;
            var paymentMethod = new PaymentMethod(
                buyerId,
                tokenResult.PaymentTokenId,
                string.IsNullOrWhiteSpace(tokenResult.Brand) ? null : tokenResult.Brand,
                last4,
                string.IsNullOrWhiteSpace(tokenResult.Expiry) ? card.Expiry : tokenResult.Expiry,
                string.IsNullOrWhiteSpace(tokenResult.CardholderName) ? card.Name : tokenResult.CardholderName);
            await _paymentMethodRepository.AddAsync(paymentMethod, cancellationToken);
            _logger.LogInformation("Saved payment method {PaymentMethodId} for shopper.", paymentMethod.Id);
            return paymentMethod;
        }
        finally
        {
            PaymentMethodLock.Release();
        }
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "The caller identity is missing from the token.");
        }

        return await _paymentMethodRepository.ListAsync(new PaymentMethodsByBuyerSpec(buyerId), cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "The caller identity is missing from the token.");
        }

        await PaymentMethodLock.WaitAsync(cancellationToken);
        try
        {
            var paymentMethod = await _paymentMethodRepository.FirstOrDefaultAsync(
                new PaymentMethodByIdAndBuyerSpec(paymentMethodId, buyerId), cancellationToken);
            if (paymentMethod is null)
            {
                throw new PaymentOperationException(404, "Saved payment method not found.");
            }

            if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
            {
                try
                {
                    await _payPalClient.DeletePaymentTokenAsync(paymentMethod.CardId, cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.StatusCode == 404)
                {
                }
                catch (PayPalApiException ex)
                {
                    throw new PaymentOperationException(MapPayPalStatus(ex),
                        $"Deleting the saved card failed: {ex.ToOperatorMessage()}");
                }
            }

            await _paymentMethodRepository.DeleteAsync(paymentMethod, cancellationToken);
        }
        finally
        {
            PaymentMethodLock.Release();
        }
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (from > to)
        {
            throw new PaymentOperationException(400, "The 'from' date-time must be earlier than or equal to 'to'.");
        }

        var transactions = await _payPalClient.SearchTransactionsAsync(from, to, cancellationToken);
        var allOrders = await _orderRepository.ListAsync(new AllOrdersSpec(), cancellationToken);
        var allRefunds = await _refundRepository.ListAsync(new AllOrderRefundsSpec(), cancellationToken);
        var ordersById = allOrders.ToDictionary(o => o.Id);

        var payPalIdToOrderId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in allOrders)
        {
            AddIdentifier(payPalIdToOrderId, order.PayPalOrderId, order.Id);
            AddIdentifier(payPalIdToOrderId, order.PayPalAuthorizationId, order.Id);
            AddIdentifier(payPalIdToOrderId, order.PayPalCaptureId, order.Id);
        }
        foreach (var refund in allRefunds)
        {
            AddIdentifier(payPalIdToOrderId, refund.PayPalRefundId, refund.OrderId);
        }

        var report = new ReconciliationReport
        {
            From = from,
            To = to
        };

        var matchedOrderIds = new HashSet<int>();
        foreach (var transaction in transactions)
        {
            var matchedOrderId = MatchTransactionToOrder(transaction, ordersById, payPalIdToOrderId);
            report.PayPalTransactions.Add(new ReconciliationTransaction
            {
                Transaction = transaction,
                MatchedOrderId = matchedOrderId
            });

            if (matchedOrderId.HasValue)
            {
                report.MatchedTransactionCount++;
                matchedOrderIds.Add(matchedOrderId.Value);
            }
            else
            {
                report.UnmatchedTransactionCount++;
            }
        }

        var ordersInRange = allOrders.Where(o => o.OrderDate >= from && o.OrderDate <= to);
        foreach (var order in ordersInRange)
        {
            var summary = new ReconciliationOrder
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = RoundMoney(order.Total()),
                Currency = order.PaymentCurrency,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.PayPalAuthorizationId,
                CaptureId = order.PayPalCaptureId,
                CapturedAmount = order.CapturedAmount,
                RefundedAmount = order.RefundedAmount
            };

            if (matchedOrderIds.Contains(order.Id))
            {
                report.MatchedOrders.Add(summary);
            }
            else
            {
                report.UnmatchedOrders.Add(summary);
            }
        }

        return report;
    }

    private async Task RenewAuthorizationAsync(Order order, decimal amount, string currency, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentOperationException(409, "The order has no PayPal authorization to renew.");
        }

        try
        {
            var renewed = await _payPalClient.ReauthorizeAuthorizationAsync(
                order.PayPalAuthorizationId!,
                amount,
                currency,
                BuildRequestId($"eshop-reauth-{order.Id}-{order.PayPalAuthorizationId}"),
                cancellationToken);

            var newAuthorizationId = string.IsNullOrWhiteSpace(renewed.AuthorizationId)
                ? order.PayPalAuthorizationId!
                : renewed.AuthorizationId;
            order.MarkReauthorized(
                newAuthorizationId,
                string.IsNullOrWhiteSpace(renewed.Status) ? "CREATED" : renewed.Status,
                renewed.ExpirationTime ?? DateTimeOffset.UtcNow.AddDays(3),
                DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            _logger.LogWarning("PayPal reauthorization failed for order {OrderId}: {Message} (debug_id {DebugId}).", order.Id, ex.Message, ex.DebugId ?? string.Empty);
            throw new PaymentOperationException(409,
                $"PayPal could not renew the authorization: {ex.ToOperatorMessage()}. The authorization is no longer usable; cancel the order or collect a new payment.");
        }
    }

    private static int? MatchTransactionToOrder(
        PayPalTransaction transaction,
        IReadOnlyDictionary<int, Order> ordersById,
        IReadOnlyDictionary<string, int> payPalIdToOrderId)
    {
        if (!string.IsNullOrWhiteSpace(transaction.CustomField) &&
            int.TryParse(transaction.CustomField, NumberStyles.Integer, CultureInfo.InvariantCulture, out var customOrderId) &&
            ordersById.ContainsKey(customOrderId))
        {
            return customOrderId;
        }

        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId))
        {
            var invoiceParts = transaction.InvoiceId.Split('-');
            if (invoiceParts.Length >= 2 &&
                invoiceParts[0].Equals("ESHOP", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(invoiceParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var invoiceOrderId) &&
                ordersById.ContainsKey(invoiceOrderId))
            {
                return invoiceOrderId;
            }
        }

        if (!string.IsNullOrWhiteSpace(transaction.ReferenceId) &&
            payPalIdToOrderId.TryGetValue(transaction.ReferenceId, out var referenceOrderId))
        {
            return referenceOrderId;
        }

        if (!string.IsNullOrWhiteSpace(transaction.TransactionId) &&
            payPalIdToOrderId.TryGetValue(transaction.TransactionId, out var transactionOrderId))
        {
            return transactionOrderId;
        }

        return null;
    }

    private static void AddIdentifier(Dictionary<string, int> map, string? identifier, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(identifier))
        {
            map[identifier] = orderId;
        }
    }

    private string GetCurrency()
    {
        if (string.IsNullOrWhiteSpace(_settings.Currency))
        {
            throw new PaymentOperationException(500, "PayPal currency is not configured. Set PayPal:Currency (PAYPAL_CURRENCY).");
        }

        return _settings.Currency.Trim().ToUpperInvariant();
    }

    private static void ValidateCard(PayPalCardDetails? card)
    {
        if (card is null)
        {
            throw new PaymentOperationException(400, "Provide either card details or a paymentMethodId for a saved card.");
        }

        if (string.IsNullOrWhiteSpace(card.Name) ||
            string.IsNullOrWhiteSpace(card.Number) ||
            string.IsNullOrWhiteSpace(card.Expiry) ||
            string.IsNullOrWhiteSpace(card.SecurityCode))
        {
            throw new PaymentOperationException(400, "Card name, number, expiry, and securityCode are required.");
        }
    }

    private static PayPalCardDetails NormalizeCard(PayPalCardDetails card)
    {
        return new PayPalCardDetails
        {
            Name = card.Name.Trim(),
            Number = card.Number.Replace(" ", string.Empty).Replace("-", string.Empty).Trim(),
            Expiry = NormalizeExpiry(card.Expiry),
            SecurityCode = card.SecurityCode.Trim(),
            BillingAddress = card.BillingAddress
        };
    }

    public static string NormalizeExpiry(string expiry)
    {
        var trimmed = expiry.Trim();
        if (trimmed.Length == 7 && trimmed[4] == '-' &&
            int.TryParse(trimmed.AsSpan(0, 4), out var year) &&
            int.TryParse(trimmed.AsSpan(5, 2), out var month) &&
            month >= 1 && month <= 12)
        {
            return $"{year:0000}-{month:00}";
        }

        var parts = trimmed.Split('/', '-');
        if (parts.Length == 2 && int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var y))
        {
            if (y < 100)
            {
                y += 2000;
            }

            if (m >= 1 && m <= 12 && y >= 2000)
            {
                return $"{y:0000}-{m:00}";
            }
        }

        throw new PaymentOperationException(400, "Card expiry must be in YYYY-MM format (for example 2030-12) or MM/YYYY.");
    }

    private static decimal RoundMoney(decimal value)
    {
        return Math.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    private static int MapPayPalStatus(PayPalApiException ex)
    {
        return ex.StatusCode switch
        {
            400 => 422,
            404 => 422,
            409 => 409,
            422 => 422,
            _ => 502
        };
    }

    private static string BuildRequestId(string value)
    {
        if (value.Length <= 108)
        {
            return value;
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
        return $"{value[..60]}-{hash[..32]}";
    }
}
