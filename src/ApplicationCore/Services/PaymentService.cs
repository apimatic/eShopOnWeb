using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<CatalogItem> _catalogItemRepository;
    private readonly IRepository<PaymentMethod> _paymentMethodRepository;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalOptions _options;
    private readonly IAppLogger<PaymentService> _logger;

    public PaymentService(
        IRepository<Order> orderRepository,
        IRepository<CatalogItem> catalogItemRepository,
        IRepository<PaymentMethod> paymentMethodRepository,
        IPayPalClient payPalClient,
        PayPalOptions options,
        IAppLogger<PaymentService> logger)
    {
        _orderRepository = orderRepository;
        _catalogItemRepository = catalogItemRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _payPalClient = payPalClient;
        _options = options;
        _logger = logger;
    }

    public async Task<OrderView> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderLineModel> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("A signed-in shopper is required to place an order.");
        }

        if (items == null || items.Count == 0)
        {
            throw new PaymentValidationException("At least one catalog item is required to place an order.");
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentValidationException("Order item quantities must be greater than zero.");
        }

        var groupedItems = items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new OrderLineModel(g.Key, g.Sum(x => x.Quantity)))
            .ToList();

        var catalogItemIds = groupedItems.Select(i => i.CatalogItemId).ToArray();
        var catalogItems = await _catalogItemRepository.ListAsync(
            new CatalogItemsSpecification(catalogItemIds),
            cancellationToken);

        var missingIds = catalogItemIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentValidationException($"Unknown catalog item id(s): {string.Join(", ", missingIds)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in groupedItems)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        await _orderRepository.AddAsync(order, cancellationToken);

        var currency = GetCurrency();
        var payment = new Payment(order.Id, buyerId, RoundMoney(order.Total()), currency);
        order.AttachPayment(payment);
        await _orderRepository.UpdateAsync(order, cancellationToken);

        return MapOrder(order);
    }

    public Task<OrderView> PayOrderAsync(
        string buyerId,
        int orderId,
        PayPalCardDetails? card,
        int? savedPaymentMethodId,
        string? savedVaultId,
        CancellationToken cancellationToken = default)
    {
        return WithOrderLockAsync(orderId, async () =>
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderWithPaymentByIdSpec(orderId),
                cancellationToken);

            if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentNotFoundException($"Order {orderId} was not found for the signed-in shopper.");
            }

            if (order.Payment == null)
            {
                var currency = GetCurrency();
                var payment = new Payment(order.Id, order.BuyerId, RoundMoney(order.Total()), currency);
                order.AttachPayment(payment);
                await _orderRepository.UpdateAsync(order, cancellationToken);
            }

            var orderPayment = order.Payment!;

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled)
            {
                throw new PaymentConflictException($"Order {orderId} has already been fulfilled.");
            }

            if (orderPayment.Status == OrderPaymentStatus.Cancelled)
            {
                throw new PaymentConflictException($"Order {orderId} was cancelled and cannot be paid.");
            }

            if (orderPayment.Status is OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
            {
                return MapOrder(order);
            }

            string? vaultId = null;
            if (savedPaymentMethodId.HasValue)
            {
                var savedCard = await _paymentMethodRepository.FirstOrDefaultAsync(
                    new PaymentMethodByIdAndOwnerSpec(savedPaymentMethodId.Value, buyerId),
                    cancellationToken);
                if (savedCard == null)
                {
                    throw new PaymentNotFoundException($"Saved payment method {savedPaymentMethodId.Value} was not found for the signed-in shopper.");
                }

                vaultId = savedCard.CardId;
                if (string.IsNullOrWhiteSpace(vaultId))
                {
                    throw new PaymentConflictException("The saved payment method does not have a usable PayPal vault token.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(savedVaultId))
            {
                var savedCards = await _paymentMethodRepository.ListAsync(
                    new PaymentMethodsByOwnerSpec(buyerId),
                    cancellationToken);
                var savedCard = savedCards.FirstOrDefault(c =>
                    string.Equals(c.CardId, savedVaultId, StringComparison.Ordinal));
                if (savedCard == null)
                {
                    throw new PaymentNotFoundException("The specified saved card was not found for the signed-in shopper.");
                }

                vaultId = savedCard.CardId;
            }
            else if (card == null)
            {
                throw new PaymentValidationException("Provide card details or a saved paymentMethodId to pay for the order.");
            }

            var amount = RoundMoney(order.Total());
            var requestId = orderPayment.PendingPayPalRequestId;
            var invoiceId = orderPayment.InvoiceId;
            if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(invoiceId))
            {
                requestId = $"pay-{orderId}-{Guid.NewGuid():N}";
                invoiceId = $"ESHOP-ORDER-{orderId}-{Guid.NewGuid():N}";
                orderPayment.PreparePayPalAttempt(requestId, invoiceId);
                await _orderRepository.UpdateAsync(order, cancellationToken);
            }

            var orderReference = $"ESHOP-ORDER-{orderId}";
            try
            {
                PayPalAuthorizationResult result;
                if (!string.IsNullOrWhiteSpace(vaultId))
                {
                    result = await _payPalClient.AuthorizeWithVaultIdAsync(
                        vaultId!,
                        amount,
                        orderPayment.Currency,
                        orderReference,
                        invoiceId!,
                        requestId!,
                        cancellationToken);
                }
                else
                {
                    result = await _payPalClient.AuthorizeWithCardAsync(
                        card!,
                        amount,
                        orderPayment.Currency,
                        orderReference,
                        invoiceId!,
                        requestId!,
                        cancellationToken);
                }

                orderPayment.MarkAuthorized(
                    result.PayPalOrderId,
                    result.AuthorizationId,
                    result.AuthorizationStatus,
                    result.AuthorizationCreatedAt,
                    result.AuthorizationExpiresAt,
                    invoiceId!,
                    result.CardBrand,
                    result.CardLast4);

                await _orderRepository.UpdateAsync(order, cancellationToken);
                return MapOrder(order);
            }
            catch (Exception ex) when (ex is PaymentProviderException or PaymentChallengeRequiredException)
            {
                orderPayment.ClearPendingPayPalRequestId();
                try
                {
                    await _orderRepository.UpdateAsync(order, cancellationToken);
                }
                catch (Exception cleanupException)
                {
                    _logger.LogWarning("Failed to clear pending PayPal request for order {OrderId}: {Message}", orderId, cleanupException.Message);
                }

                throw;
            }
        }, cancellationToken);
    }

    public Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return WithOrderLockAsync(orderId, async () =>
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderWithPaymentByIdSpec(orderId),
                cancellationToken);

            if (order == null)
            {
                throw new PaymentNotFoundException($"Order {orderId} was not found.");
            }

            var payment = order.Payment;
            if (payment == null)
            {
                throw new PaymentConflictException($"Order {orderId} has no payment record and cannot be fulfilled.");
            }

            if (payment.Status is OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
            {
                if (order.FulfilmentStatus != OrderFulfilmentStatus.Fulfilled)
                {
                    order.MarkFulfilled();
                    await _orderRepository.UpdateAsync(order, cancellationToken);
                }

                return MapOrder(order);
            }

            if (payment.Status == OrderPaymentStatus.Cancelled)
            {
                throw new PaymentConflictException($"Order {orderId} was cancelled and cannot be fulfilled.");
            }

            if (payment.Status != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new PaymentConflictException(
                    $"Order {orderId} is not authorized. The shopper must pay for the order before it can be fulfilled.");
            }

            var authorizationId = payment.AuthorizationId;
            var amount = RoundMoney(order.Total());

            PayPalAuthorizationInfo? authorizationInfo = null;
            try
            {
                authorizationInfo = await _payPalClient.GetAuthorizationAsync(authorizationId, cancellationToken);
            }
            catch (PaymentProviderException ex)
            {
                _logger.LogWarning(
                    "Unable to read PayPal authorization {AuthorizationId} before capture for order {OrderId}: {Message}",
                    authorizationId,
                    orderId,
                    ex.Message);
            }

            if (authorizationInfo != null)
            {
                if (string.Equals(authorizationInfo.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentConflictException(
                        $"The PayPal authorization for order {orderId} was voided and cannot be captured. The shopper must authorize payment again.");
                }

                if (string.Equals(authorizationInfo.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentConflictException(
                        $"The PayPal authorization for order {orderId} has already been captured.");
                }
            }

            var now = DateTimeOffset.UtcNow;
            var createdAt = authorizationInfo?.CreatedAt ?? payment.AuthorizationCreatedAt;
            var expiresAt = authorizationInfo?.ExpiresAt ?? payment.AuthorizationExpiresAt;
            var isStale =
                string.Equals(authorizationInfo?.Status, "EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                (expiresAt.HasValue && expiresAt.Value <= now) ||
                (createdAt.HasValue && now > createdAt.Value.AddDays(3));

            if (isStale)
            {
                var renewed = await TryRenewAuthorizationAsync(payment, orderId, amount, cancellationToken);
                if (renewed != null)
                {
                    payment.UpdateAuthorization(
                        renewed.AuthorizationId,
                        renewed.AuthorizationStatus,
                        renewed.AuthorizationCreatedAt,
                        renewed.AuthorizationExpiresAt);
                    authorizationId = renewed.AuthorizationId;
                    await _orderRepository.UpdateAsync(order, cancellationToken);
                }
            }

            PayPalCaptureResult capture;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    payment.Currency,
                    $"capture-{orderId}-{Guid.NewGuid():N}",
                    cancellationToken);
            }
            catch (PaymentProviderException ex) when (IsAuthorizationExpired(ex))
            {
                var renewed = await TryRenewAuthorizationAsync(payment, orderId, amount, cancellationToken, requireSuccess: true);
                payment.UpdateAuthorization(
                    renewed!.AuthorizationId,
                    renewed.AuthorizationStatus,
                    renewed.AuthorizationCreatedAt,
                    renewed.AuthorizationExpiresAt);
                authorizationId = renewed.AuthorizationId;
                await _orderRepository.UpdateAsync(order, cancellationToken);

                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(
                        authorizationId,
                        amount,
                        payment.Currency,
                        $"capture-{orderId}-{Guid.NewGuid():N}",
                        cancellationToken);
                }
                catch (PaymentProviderException retryException) when (IsAuthorizationExpired(retryException))
                {
                    throw new PaymentConflictException(
                        $"The PayPal authorization for order {orderId} is expired and could not be renewed automatically " +
                        $"({retryException.PayPalIssue ?? "AUTHORIZATION_EXPIRED"}). The shopper must authorize the payment again before this order can be fulfilled.");
                }
            }

            payment.MarkCaptured(
                capture.CaptureId,
                capture.Status,
                RoundMoney(capture.CapturedAmount),
                RoundMoney(capture.PayPalFee),
                RoundMoney(capture.NetAmount));
            order.MarkFulfilled();
            await _orderRepository.UpdateAsync(order, cancellationToken);

            return MapOrder(order);
        }, cancellationToken);
    }

    public Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return WithOrderLockAsync(orderId, async () =>
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderWithPaymentByIdSpec(orderId),
                cancellationToken);

            if (order == null)
            {
                throw new PaymentNotFoundException($"Order {orderId} was not found.");
            }

            var payment = order.Payment;
            if (payment == null)
            {
                throw new PaymentConflictException($"Order {orderId} has no payment record.");
            }

            if (payment.Status == OrderPaymentStatus.Cancelled || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
            {
                return MapOrder(order);
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled ||
                payment.Status is OrderPaymentStatus.Captured
                    or OrderPaymentStatus.PartiallyRefunded
                    or OrderPaymentStatus.Refunded)
            {
                throw new PaymentConflictException(
                    $"Order {orderId} has already been captured or fulfilled. Use the refunds endpoint instead of cancelling.");
            }

            if (payment.Status == OrderPaymentStatus.Authorized && !string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(
                        payment.AuthorizationId,
                        $"void-{orderId}-{Guid.NewGuid():N}",
                        cancellationToken);
                }
                catch (PaymentProviderException ex) when (IsAlreadyVoided(ex))
                {
                    _logger.LogInformation(
                        "PayPal authorization {AuthorizationId} for order {OrderId} was already voided.",
                        payment.AuthorizationId,
                        orderId);
                }
                catch (PaymentProviderException ex)
                {
                    throw new PaymentConflictException(
                        $"PayPal could not release the authorization for order {orderId}: {ex.PayPalIssue ?? ex.Message}");
                }
            }

            payment.MarkCancelled("VOIDED");
            order.MarkCancelled();
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return MapOrder(order);
        }, cancellationToken);
    }

    public Task<RefundResultView> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentValidationException("An idempotency key is required for refunds.");
        }

        idempotencyKey = idempotencyKey.Trim();

        return WithOrderLockAsync(orderId, async () =>
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderWithPaymentByIdSpec(orderId),
                cancellationToken);

            if (order == null)
            {
                throw new PaymentNotFoundException($"Order {orderId} was not found.");
            }

            var payment = order.Payment;
            if (payment == null)
            {
                throw new PaymentConflictException($"Order {orderId} has no payment record.");
            }

            var existing = payment.FindRefundByKey(idempotencyKey);
            if (existing != null)
            {
                return MapRefundResult(order, existing);
            }

            if (payment.Status is not (OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded))
            {
                throw new PaymentConflictException(
                    $"Order {orderId} cannot be refunded while its payment status is {payment.Status}. Only captured payments can be refunded.");
            }

            if (string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                throw new PaymentConflictException($"Order {orderId} does not have a PayPal capture id to refund.");
            }

            var captured = payment.CapturedAmount ?? 0m;
            var remaining = RoundMoney(captured - payment.RefundedAmount);
            if (remaining <= 0m)
            {
                throw new PaymentConflictException($"Order {orderId} has already been fully refunded.");
            }

            var refundAmount = amount.HasValue ? RoundMoney(amount.Value) : remaining;
            if (refundAmount <= 0m)
            {
                throw new PaymentValidationException("The refund amount must be greater than zero.");
            }

            if (refundAmount > remaining)
            {
                throw new PaymentValidationException(
                    $"The requested refund amount {refundAmount:0.00} exceeds the remaining refundable amount {remaining:0.00} for order {orderId}.");
            }

            var customId = $"ESHOP-ORDER-{orderId}-REFUND";
            var result = await _payPalClient.RefundCaptureAsync(
                payment.CaptureId,
                refundAmount,
                payment.Currency,
                idempotencyKey,
                customId,
                cancellationToken);

            var reportedAmount = result.Amount > 0m ? RoundMoney(result.Amount) : refundAmount;
            var refund = payment.AddRefund(
                result.RefundId,
                idempotencyKey,
                reportedAmount,
                string.IsNullOrWhiteSpace(result.Currency) ? payment.Currency : result.Currency,
                result.Status,
                DateTimeOffset.UtcNow);

            await _orderRepository.UpdateAsync(order, cancellationToken);
            return MapRefundResult(order, refund);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        var orders = await _orderRepository.ListAsync(new CustomerOrdersWithPaymentSpec(buyerId), cancellationToken);
        return orders
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Select(MapOrder)
            .ToList();
    }

    public async Task<SavedCardView> SavePaymentMethodAsync(
        string buyerId,
        PayPalCardDetails card,
        string? alias,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("A signed-in shopper is required to save a payment method.");
        }

        if (card == null)
        {
            throw new PaymentValidationException("Card details are required.");
        }

        var setup = await _payPalClient.CreateVaultSetupTokenAsync(
            card,
            null,
            $"vault-setup-{Guid.NewGuid():N}",
            cancellationToken);

        var token = await _payPalClient.CreateVaultPaymentTokenAsync(
            setup.SetupTokenId,
            setup.CustomerId,
            $"vault-token-{Guid.NewGuid():N}",
            cancellationToken);

        var paymentMethod = new PaymentMethod(
            buyerId,
            token.PaymentTokenId,
            token.CardBrand ?? setup.CardBrand,
            token.CardLast4 ?? setup.CardLast4,
            token.Expiry ?? setup.Expiry,
            token.CardholderName ?? setup.CardholderName ?? card.Name,
            alias);

        await _paymentMethodRepository.AddAsync(paymentMethod, cancellationToken);
        return MapSavedCard(paymentMethod);
    }

    public async Task<IReadOnlyList<SavedCardView>> GetPaymentMethodsAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        var paymentMethods = await _paymentMethodRepository.ListAsync(
            new PaymentMethodsByOwnerSpec(buyerId),
            cancellationToken);
        return paymentMethods.Select(MapSavedCard).ToList();
    }

    public async Task DeletePaymentMethodAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        var paymentMethod = await _paymentMethodRepository.FirstOrDefaultAsync(
            new PaymentMethodByIdAndOwnerSpec(paymentMethodId, buyerId),
            cancellationToken);

        if (paymentMethod == null)
        {
            throw new PaymentNotFoundException($"Saved payment method {paymentMethodId} was not found for the signed-in shopper.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPalClient.DeleteVaultPaymentTokenAsync(paymentMethod.CardId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "PayPal vault token deletion failed for payment method {PaymentMethodId}; removing it locally anyway: {Message}",
                    paymentMethodId,
                    ex.Message);
            }
        }

        paymentMethod.MarkDeleted();
        await _paymentMethodRepository.UpdateAsync(paymentMethod, cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentValidationException("The reconciliation 'from' date-time must be before or equal to 'to'.");
        }

        var transactions = await _payPalClient.SearchTransactionsAsync(from, to, cancellationToken);
        var allOrders = await _orderRepository.ListAsync(new OrdersWithPaymentSpec(), cancellationToken);

        var consideredOrders = allOrders
            .Where(o => IsOrderInRange(o, from, to))
            .OrderBy(o => o.OrderDate)
            .ThenBy(o => o.Id)
            .ToList();

        var ordersById = consideredOrders.ToDictionary(o => o.Id);
        var identifierToOrderId = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var order in consideredOrders)
        {
            AddIdentifier(identifierToOrderId, $"ESHOP-ORDER-{order.Id}", order.Id);
            AddIdentifier(identifierToOrderId, $"ESHOP-ORDER-{order.Id}-REFUND", order.Id);

            var payment = order.Payment;
            if (payment == null)
            {
                continue;
            }

            AddIdentifier(identifierToOrderId, payment.PayPalOrderId, order.Id);
            AddIdentifier(identifierToOrderId, payment.InvoiceId, order.Id);
            AddIdentifier(identifierToOrderId, payment.AuthorizationId, order.Id);
            AddIdentifier(identifierToOrderId, payment.CaptureId, order.Id);

            foreach (var refund in payment.Refunds)
            {
                AddIdentifier(identifierToOrderId, refund.RefundId, order.Id);
            }
        }

        var matchedTransactionCountByOrder = new Dictionary<int, int>();
        var reportTransactions = new List<ReconciliationTransaction>();

        foreach (var transaction in transactions)
        {
            var matchedOrderId = MatchOrderId(transaction, identifierToOrderId);
            if (matchedOrderId.HasValue)
            {
                matchedTransactionCountByOrder[matchedOrderId.Value] =
                    matchedTransactionCountByOrder.GetValueOrDefault(matchedOrderId.Value) + 1;
            }

            var view = new ReconciliationTransaction
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                PayPalReferenceIdType = transaction.PayPalReferenceIdType,
                EventCode = transaction.TransactionEventCode,
                Status = transaction.TransactionStatus,
                InitiationDate = transaction.InitiationDate,
                UpdatedDate = transaction.UpdatedDate,
                Amount = transaction.TransactionAmount,
                Currency = transaction.TransactionCurrency,
                FeeAmount = transaction.FeeAmount,
                FeeCurrency = transaction.FeeCurrency,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                Subject = transaction.Subject,
                InstrumentType = transaction.InstrumentType,
                InstrumentSubType = transaction.InstrumentSubType,
                MatchedOrderId = matchedOrderId,
                MatchedOrderPaymentStatus = matchedOrderId.HasValue && ordersById.TryGetValue(matchedOrderId.Value, out var matchedOrder)
                    ? matchedOrder.PaymentStatus.ToString()
                    : null
            };
            reportTransactions.Add(view);
        }

        var reportOrders = consideredOrders.Select(order =>
        {
            var matchedCount = matchedTransactionCountByOrder.GetValueOrDefault(order.Id);
            var payment = order.Payment;
            return new ReconciliationOrder
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                OrderDate = order.OrderDate,
                Total = RoundMoney(order.Total()),
                Currency = payment?.Currency ?? GetCurrency(),
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                InvoiceId = payment?.InvoiceId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                CapturedAmount = payment?.CapturedAmount,
                RefundedAmount = payment?.RefundedAmount ?? 0m,
                Refunds = payment?.Refunds.Select(MapRefund).ToList() ?? new List<RefundView>(),
                Matched = matchedCount > 0,
                MatchedTransactionCount = matchedCount
            };
        }).ToList();

        var unmatchedPayPal = reportTransactions
            .Where(t => t.MatchedOrderId == null)
            .ToList();

        var unmatchedOrders = reportOrders
            .Where(o => !o.Matched && IsExpectedToHavePayPalRecord(o.PaymentStatus))
            .ToList();

        var matches = reportTransactions
            .Where(t => t.MatchedOrderId.HasValue)
            .Select(t => new ReconciliationMatch
            {
                OrderId = t.MatchedOrderId!.Value,
                TransactionId = t.TransactionId,
                PayPalReferenceId = t.PayPalReferenceId,
                EventCode = t.EventCode,
                Amount = t.Amount,
                Currency = t.Currency,
                InitiationDate = t.InitiationDate
            })
            .ToList();

        return new ReconciliationReport
        {
            From = from,
            To = to,
            Currency = GetCurrency(),
            PayPalTransactionCount = reportTransactions.Count,
            EShopOrderCount = reportOrders.Count,
            MatchedCount = matches.Count,
            PayPalTransactions = reportTransactions,
            UnmatchedPayPalTransactions = unmatchedPayPal,
            Orders = reportOrders,
            UnmatchedOrders = unmatchedOrders,
            Matches = matches
        };
    }

    private async Task<PayPalAuthorizationResult?> TryRenewAuthorizationAsync(
        Payment payment,
        int orderId,
        decimal amount,
        CancellationToken cancellationToken,
        bool requireSuccess = false)
    {
        try
        {
            return await _payPalClient.ReauthorizeAsync(
                payment.AuthorizationId!,
                amount,
                payment.Currency,
                $"reauth-{orderId}-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PaymentProviderException ex) when (!requireSuccess &&
            string.Equals(ex.PayPalIssue, "REAUTHORIZATION_TOO_SOON", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        catch (PaymentProviderException ex)
        {
            throw new PaymentConflictException(
                $"The PayPal authorization for order {orderId} is stale and could not be renewed " +
                $"({ex.PayPalIssue ?? "REAUTHORIZATION_FAILED"}: {ex.Message}). " +
                "The shopper must authorize the payment again before this order can be fulfilled.");
        }
    }

    private static bool IsAuthorizationExpired(PaymentProviderException exception)
    {
        if (!string.IsNullOrWhiteSpace(exception.PayPalIssue) &&
            exception.PayPalIssue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return exception.Message.Contains("expired", StringComparison.OrdinalIgnoreCase) &&
            !exception.Message.Contains("reauthorization", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoided(PaymentProviderException exception)
    {
        if (exception.StatusCode == 404)
        {
            return true;
        }

        var issue = exception.PayPalIssue ?? string.Empty;
        return issue.Contains("VOIDED", StringComparison.OrdinalIgnoreCase) ||
            issue.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddIdentifier(Dictionary<string, int> map, string? identifier, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(identifier))
        {
            map[identifier] = orderId;
        }
    }

    private static int? MatchOrderId(PayPalTransactionInfo transaction, Dictionary<string, int> identifierToOrderId)
    {
        if (!string.IsNullOrWhiteSpace(transaction.TransactionId) &&
            identifierToOrderId.TryGetValue(transaction.TransactionId, out var byTransactionId))
        {
            return byTransactionId;
        }

        if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) &&
            identifierToOrderId.TryGetValue(transaction.PayPalReferenceId, out var byReferenceId))
        {
            return byReferenceId;
        }

        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId) &&
            identifierToOrderId.TryGetValue(transaction.InvoiceId, out var byInvoiceId))
        {
            return byInvoiceId;
        }

        if (!string.IsNullOrWhiteSpace(transaction.CustomField) &&
            identifierToOrderId.TryGetValue(transaction.CustomField, out var byCustomField))
        {
            return byCustomField;
        }

        return null;
    }

    private static bool IsOrderInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        if (IsInRange(order.OrderDate, from, to))
        {
            return true;
        }

        var payment = order.Payment;
        if (payment == null)
        {
            return false;
        }

        if (IsInRange(payment.AuthorizedAt, from, to) ||
            IsInRange(payment.CapturedAt, from, to) ||
            IsInRange(payment.CancelledAt, from, to))
        {
            return true;
        }

        return payment.Refunds.Any(r => IsInRange(r.CreatedAt, from, to));
    }

    private static bool IsInRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to) =>
        value.HasValue && value.Value >= from && value.Value <= to;

    private static bool IsExpectedToHavePayPalRecord(string paymentStatus) =>
        paymentStatus is nameof(OrderPaymentStatus.Authorized)
            or nameof(OrderPaymentStatus.Captured)
            or nameof(OrderPaymentStatus.PartiallyRefunded)
            or nameof(OrderPaymentStatus.Refunded);

    private OrderView MapOrder(Order order)
    {
        var payment = order.Payment;
        var refunds = payment?.Refunds
            .OrderBy(r => r.CreatedAt)
            .Select(MapRefund)
            .ToList() ?? new List<RefundView>();

        var currency = payment?.Currency ?? GetCurrency();
        var total = RoundMoney(order.Total());

        var paymentView = payment == null
            ? new PaymentView(
                OrderPaymentStatus.AwaitingPayment.ToString(),
                currency,
                total,
                null, null, null, null, null, null, null,
                null, null, null, null, null, null,
                0m,
                total,
                null,
                null,
                null,
                refunds)
            : new PaymentView(
                payment.Status.ToString(),
                payment.Currency,
                RoundMoney(payment.Amount),
                payment.PayPalOrderId,
                payment.InvoiceId,
                payment.AuthorizationId,
                payment.AuthorizationStatus,
                payment.AuthorizationCreatedAt,
                payment.AuthorizationExpiresAt,
                payment.AuthorizedAt,
                payment.CaptureId,
                payment.CaptureStatus,
                payment.CapturedAmount,
                payment.PayPalFee,
                payment.NetAmount,
                payment.CapturedAt,
                RoundMoney(payment.RefundedAmount),
                RoundMoney(payment.RemainingRefundableAmount),
                payment.CancelledAt,
                payment.SavedCardBrand,
                payment.SavedCardLast4,
                refunds);

        var items = order.OrderItems.Select(i => new OrderItemView(
            i.ItemOrdered.CatalogItemId,
            i.ItemOrdered.ProductName,
            i.UnitPrice,
            i.Units,
            RoundMoney(i.UnitPrice * i.Units))).ToList();

        return new OrderView(
            order.Id,
            order.BuyerId,
            order.OrderDate,
            total,
            currency,
            order.PaymentStatus.ToString(),
            order.FulfilmentStatus.ToString(),
            payment?.PayPalOrderId,
            payment?.AuthorizationId,
            payment?.AuthorizationStatus,
            payment?.AuthorizationExpiresAt,
            payment?.CaptureId,
            payment?.CaptureStatus,
            payment?.CapturedAmount,
            payment?.PayPalFee,
            payment?.NetAmount,
            RoundMoney(payment?.RefundedAmount ?? 0m),
            RoundMoney(payment?.RemainingRefundableAmount ?? total),
            refunds,
            items,
            paymentView);
    }

    private static RefundView MapRefund(PaymentRefund refund) =>
        new RefundView(
            refund.RefundId,
            refund.IdempotencyKey,
            RoundMoney(refund.Amount),
            refund.Currency,
            refund.Status,
            refund.CreatedAt);

    private static RefundResultView MapRefundResult(Order order, PaymentRefund refund)
    {
        var payment = order.Payment!;
        return new RefundResultView(
            order.Id,
            MapRefund(refund),
            payment.Status.ToString(),
            RoundMoney(payment.CapturedAmount ?? 0m),
            RoundMoney(payment.RefundedAmount),
            RoundMoney(payment.RemainingRefundableAmount));
    }

    private static SavedCardView MapSavedCard(PaymentMethod paymentMethod) =>
        new SavedCardView(
            paymentMethod.Id,
            paymentMethod.Brand,
            paymentMethod.Last4,
            paymentMethod.Expiry,
            paymentMethod.CardholderName,
            paymentMethod.Alias,
            paymentMethod.CreatedAt);

    private string GetCurrency()
    {
        if (string.IsNullOrWhiteSpace(_options.Currency))
        {
            throw new PaymentConfigurationException("PayPal:Currency is not configured.");
        }

        return _options.Currency.Trim().ToUpperInvariant();
    }

    private static decimal RoundMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static async Task<T> WithOrderLockAsync<T>(
        int orderId,
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        var gate = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }
}
