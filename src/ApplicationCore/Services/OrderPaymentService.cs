using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class OrderPaymentService : IOrderPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private const int TransactionPageSize = 500;

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<CatalogItem> _catalogItemRepository;
    private readonly IRepository<PaymentMethod> _paymentMethodRepository;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalSettings _payPalSettings;
    private readonly IPaymentLockService _lockService;

    public OrderPaymentService(
        IRepository<Order> orderRepository,
        IRepository<CatalogItem> catalogItemRepository,
        IRepository<PaymentMethod> paymentMethodRepository,
        IPayPalClient payPalClient,
        PayPalSettings payPalSettings,
        IPaymentLockService lockService)
    {
        _orderRepository = orderRepository;
        _catalogItemRepository = catalogItemRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _payPalClient = payPalClient;
        _payPalSettings = payPalSettings;
        _lockService = lockService;
    }

    public async Task<OrderResult> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItemInput> items,
        ShippingAddressInput? shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("An authenticated shopper is required.");
        }

        if (items is null || items.Count == 0)
        {
            throw new PaymentValidationException("At least one catalog item is required to create an order.");
        }

        if (items.Any(i => i.CatalogItemId <= 0))
        {
            throw new PaymentValidationException("Catalog item ids must be positive integers.");
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentValidationException("Order item quantities must be positive integers.");
        }

        var groupedItems = items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new CreateOrderItemInput
            {
                CatalogItemId = g.Key,
                Quantity = g.Sum(x => x.Quantity)
            })
            .ToList();

        var catalogItems = await _catalogItemRepository.ListAsync(
            new CatalogItemsSpecification(groupedItems.Select(i => i.CatalogItemId).ToArray()),
            cancellationToken);

        var missingIds = groupedItems
            .Select(i => i.CatalogItemId)
            .Where(id => catalogItems.All(c => c.Id != id))
            .ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentValidationException($"Catalog item(s) not found: {string.Join(", ", missingIds)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var input in groupedItems)
        {
            var catalogItem = catalogItems.First(c => c.Id == input.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, input.Quantity));
        }

        var address = BuildAddress(shippingAddress);
        var order = new Order(buyerId, address, orderItems);
        order.SetCurrency(RequireCurrency());

        await _orderRepository.AddAsync(order, cancellationToken);
        return MapOrder(order);
    }

    public async Task<OrderResult> PayOrderAsync(
        string buyerId,
        int orderId,
        PayPalCardDetails? card,
        int? paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("An authenticated shopper is required.");
        }

        if (card is not null && paymentMethodId.HasValue)
        {
            throw new PaymentValidationException("Provide either card details or a saved payment method, not both.");
        }

        if (card is null && !paymentMethodId.HasValue)
        {
            throw new PaymentValidationException("Card details or a saved payment method are required.");
        }

        if (paymentMethodId.HasValue && paymentMethodId.Value <= 0)
        {
            throw new PaymentValidationException("Payment method id must be a positive integer.");
        }

        var normalizedCard = card is null ? null : CardInputValidator.NormalizeAndValidate(card);

        await using var handle = await _lockService.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Authorized || order.PaymentStatus == PaymentStatus.Authorized)
        {
            return MapOrder(order);
        }

        if (order.Status == OrderStatus.Fulfilled)
        {
            throw new PaymentConflictException($"Order {orderId} has already been fulfilled.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentConflictException($"Order {orderId} has been cancelled.");
        }

        if (order.Status != OrderStatus.AwaitingPayment)
        {
            throw new PaymentConflictException($"Order {orderId} is not awaiting payment.");
        }

        string? vaultId = null;
        if (paymentMethodId.HasValue)
        {
            var savedMethod = await _paymentMethodRepository.FirstOrDefaultAsync(
                new PaymentMethodByIdAndOwnerSpecification(paymentMethodId.Value, buyerId),
                cancellationToken);
            if (savedMethod is null)
            {
                throw new PaymentNotFoundException($"Saved payment method {paymentMethodId.Value} was not found.");
            }
            vaultId = savedMethod.CardId;
        }

        var currency = RequireCurrency();
        var total = PaymentHelpers.RoundMoney(order.Total());
        if (total <= 0m)
        {
            throw new PaymentValidationException("Order total must be greater than zero.");
        }

        var marker = PaymentHelpers.OrderMarker(order.Id);
        var attemptKey = order.PaymentAttemptKey;
        if (string.IsNullOrWhiteSpace(attemptKey))
        {
            attemptKey = $"esw-pay-{order.Id}-{Guid.NewGuid():N}";
            order.BeginPaymentAttempt(attemptKey);
            await _orderRepository.UpdateAsync(order, cancellationToken);
        }

        PayPalCreateOrderResult createResult;
        try
        {
            var attemptSuffix = attemptKey.Length > 12 ? attemptKey[^12..] : attemptKey;
            var createInvoiceId = $"{marker}-{attemptSuffix}";
            createResult = await _payPalClient.CreateAuthorizedOrderAsync(
                total,
                currency,
                marker,
                createInvoiceId,
                normalizedCard,
                vaultId,
                attemptKey,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            if (PaymentHelpers.LooksLikePayerActionRequired(ex))
            {
                order.ClearPaymentAttempt();
                order.MarkPaymentFailed("PayPal requires shopper approval in a browser.");
                await _orderRepository.UpdateAsync(order, cancellationToken);
                throw new PaymentActionRequiredException(
                    "PayPal requires shopper approval in a browser to complete this card payment; this API does not perform an approval round-trip.");
            }

            order.ClearPaymentAttempt();
            order.MarkPaymentFailed(ex.IssueSummary());
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw PaymentHelpers.ToProviderException(ex, "authorization");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Keep the PayPal-Request-Id so a retry is idempotent at PayPal.
            throw new PaymentProviderException("The PayPal authorization request did not complete. Retry the same payment request.", 502);
        }

        if (createResult.PayerActionRequired || string.Equals(createResult.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            order.ClearPaymentAttempt();
            order.MarkPaymentFailed("PayPal requires shopper approval in a browser.");
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentActionRequiredException(
                "PayPal requires shopper approval in a browser to complete this card payment; this API does not perform an approval round-trip.");
        }

        var authorization = createResult.Authorization;
        if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            if (string.Equals(createResult.Status, "CREATED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(createResult.Status, "APPROVED", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    authorization = await _payPalClient.AuthorizeOrderAsync(
                        createResult.OrderId,
                        $"{attemptKey}-auth",
                        cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    if (PaymentHelpers.LooksLikePayerActionRequired(ex))
                    {
                        order.ClearPaymentAttempt();
                        order.MarkPaymentFailed("PayPal requires shopper approval in a browser.");
                        await _orderRepository.UpdateAsync(order, cancellationToken);
                        throw new PaymentActionRequiredException(
                            "PayPal requires shopper approval in a browser to complete this card payment; this API does not perform an approval round-trip.");
                    }

                    order.ClearPaymentAttempt();
                    order.MarkPaymentFailed(ex.IssueSummary());
                    await _orderRepository.UpdateAsync(order, cancellationToken);
                    throw PaymentHelpers.ToProviderException(ex, "authorization");
                }
            }
        }

        if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            order.ClearPaymentAttempt();
            order.MarkPaymentFailed($"PayPal order status was {createResult.Status} without an authorization.");
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentProviderException(
                $"PayPal did not return an authorization for order {order.Id} (PayPal order {createResult.OrderId}, status {createResult.Status}).");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            order.ClearPaymentAttempt();
            order.MarkPaymentFailed($"PayPal authorization status was {authorization.Status}.");
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentProviderException(
                $"PayPal did not authorize order {order.Id}: authorization {authorization.Id} status is {authorization.Status}.",
                422);
        }

        var authorizedAmount = PaymentHelpers.RoundMoney(authorization.Amount);
        if (authorizedAmount != total
            || (!string.IsNullOrWhiteSpace(authorization.Currency)
                && !string.Equals(authorization.Currency, currency, StringComparison.OrdinalIgnoreCase)))
        {
            order.ClearPaymentAttempt();
            order.MarkPaymentFailed($"PayPal authorization amount mismatch: {authorization.Currency} {authorizedAmount}.");
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentProviderException(
                $"PayPal authorized {authorization.Currency} {PaymentHelpers.FormatMoney(authorizedAmount)} but the order total is {currency} {PaymentHelpers.FormatMoney(total)}.");
        }

        order.MarkAuthorized(
            createResult.OrderId,
            authorization.Id,
            authorization.Status,
            authorization.ExpiresAt,
            currency,
            paymentMethodId);

        await _orderRepository.UpdateAsync(order, cancellationToken);
        return MapOrder(order);
    }

    public async Task<OrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        await using var handle = await _lockService.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Fulfilled
            || order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return MapOrder(order);
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentConflictException($"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        if (order.Status != OrderStatus.Authorized || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentConflictException(
                $"Order {orderId} is awaiting payment and has not been authorized. The shopper must pay for the order before it can be fulfilled.");
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? RequireCurrency() : order.Currency;
        var total = PaymentHelpers.RoundMoney(order.Total());
        var marker = PaymentHelpers.OrderMarker(order.Id);

        PayPalAuthorizationResult authorization;
        try
        {
            authorization = await _payPalClient.GetAuthorizationAsync(order.AuthorizationId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw PaymentHelpers.ToProviderException(ex, "authorization lookup");
        }

        if (authorization.Id is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            authorization.Id = order.AuthorizationId;
        }

        if (string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            order.UpdateAuthorization(authorization.Id, authorization.Status, authorization.ExpiresAt);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentConflictException(
                $"Order {orderId} cannot be fulfilled because PayPal authorization {authorization.Id} is {authorization.Status}. The shopper must provide a new payment authorization or the order must be cancelled.");
        }

        if (string.Equals(authorization.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
        {
            var synced = await TrySyncCapturedOrderAsync(order, cancellationToken);
            if (synced)
            {
                return MapOrder(order);
            }
        }

        var renewed = false;
        if (IsStale(order, authorization))
        {
            authorization = await RenewAuthorizationAsync(order, authorization, total, currency, cancellationToken);
            renewed = true;
        }

        PayPalCaptureResult capture;
        try
        {
            capture = await _payPalClient.CaptureAuthorizationAsync(
                authorization.Id,
                total,
                currency,
                marker,
                $"{marker}-CAP-{authorization.Id}",
                $"esw-capture-{authorization.Id}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (!renewed && PaymentHelpers.LooksLikeExpiredOrInvalidAuthorization(ex))
        {
            authorization = await RenewAuthorizationAsync(order, authorization, total, currency, cancellationToken);
            renewed = true;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    authorization.Id,
                    total,
                    currency,
                    marker,
                    $"{marker}-CAP-{authorization.Id}",
                    $"esw-capture-{authorization.Id}",
                    cancellationToken);
            }
            catch (PayPalApiException retryEx)
            {
                throw PaymentHelpers.ToProviderException(retryEx, "capture");
            }
        }
        catch (PayPalApiException ex)
        {
            throw PaymentHelpers.ToProviderException(ex, "capture");
        }

        if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            order.UpdateAuthorization(authorization.Id, authorization.Status, authorization.ExpiresAt, renewed);
            order.MarkPaymentFailed($"PayPal capture status was {capture.Status}.");
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentProviderException(
                $"PayPal capture for order {orderId} returned status {capture.Status}; the order was not marked fulfilled.",
                422);
        }

        var capturedAt = capture.CreateTime ?? DateTimeOffset.UtcNow;
        var capturedAmount = PaymentHelpers.RoundMoney(capture.Amount);
        order.UpdateAuthorization(authorization.Id, authorization.Status, authorization.ExpiresAt, renewed);
        order.MarkFulfilled(
            capture.Id,
            capture.Status,
            capturedAmount,
            capture.PayPalFee,
            capture.NetAmount,
            capturedAt);

        await _orderRepository.UpdateAsync(order, cancellationToken);
        return MapOrder(order);
    }

    public async Task<OrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        await using var handle = await _lockService.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return MapOrder(order);
        }

        if (order.Status == OrderStatus.Fulfilled
            || order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            throw new PaymentConflictException(
                $"Order {orderId} has already been fulfilled and cannot be cancelled. Use the refunds endpoint to return the captured payment.");
        }

        if (order.Status == OrderStatus.AwaitingPayment || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            order.MarkCancelled();
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return MapOrder(order);
        }

        try
        {
            var authorization = await _payPalClient.VoidAuthorizationAsync(
                order.AuthorizationId,
                $"esw-void-{order.AuthorizationId}",
                cancellationToken);

            order.UpdateAuthorization(
                string.IsNullOrWhiteSpace(authorization.Id) ? order.AuthorizationId : authorization.Id,
                string.IsNullOrWhiteSpace(authorization.Status) ? "VOIDED" : authorization.Status,
                authorization.ExpiresAt);
            order.MarkCancelled();
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return MapOrder(order);
        }
        catch (PayPalApiException ex)
        {
            var text = $"{ex.ErrorName} {ex.Issue} {ex.Description} {ex.Message}";
            if (text.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
                || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                order.UpdateAuthorization(order.AuthorizationId, "VOIDED", order.AuthorizationExpiresAt);
                order.MarkCancelled();
                await _orderRepository.UpdateAsync(order, cancellationToken);
                return MapOrder(order);
            }

            if (text.Contains("ALREADY_CAPTURED", StringComparison.OrdinalIgnoreCase)
                || text.Contains("CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentConflictException(
                    $"Order {orderId} has already been captured and cannot be cancelled. Use the refunds endpoint to return the captured payment.");
            }

            throw PaymentHelpers.ToProviderException(ex, "void");
        }
    }

    public async Task<RefundResult> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentValidationException("A non-empty idempotencyKey is required for refunds.");
        }

        var key = idempotencyKey.Trim();

        await using var handle = await _lockService.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        var existing = order.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, key, StringComparison.Ordinal));
        if (existing is not null)
        {
            return MapRefund(order, existing, wasExisting: true);
        }

        if (order.Status != OrderStatus.Fulfilled
            || string.IsNullOrWhiteSpace(order.CaptureId)
            || !order.CapturedAmount.HasValue)
        {
            throw new PaymentConflictException(
                $"Order {orderId} has not been fulfilled. Only captured payments can be refunded.");
        }

        if (order.PaymentStatus == PaymentStatus.Refunded)
        {
            throw new PaymentConflictException($"Order {orderId} has already been fully refunded.");
        }

        var remaining = PaymentHelpers.RoundMoney(order.RemainingRefundableAmount());
        if (remaining <= 0m)
        {
            throw new PaymentConflictException($"Order {orderId} has no remaining refundable amount.");
        }

        var requested = amount.HasValue ? PaymentHelpers.RoundMoney(amount.Value) : remaining;
        if (requested <= 0m)
        {
            throw new PaymentValidationException("Refund amount must be greater than zero.");
        }

        if (requested > remaining)
        {
            throw new PaymentValidationException(
                $"Refund amount {PaymentHelpers.FormatMoney(requested)} exceeds the remaining refundable amount {PaymentHelpers.FormatMoney(remaining)} for order {orderId}.");
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? RequireCurrency() : order.Currency;
        var requestId = PaymentHelpers.RefundRequestId(order.CaptureId, key);
        var customId = PaymentHelpers.RefundCustomId(order.Id, key);

        PayPalRefundResult payPalRefund;
        try
        {
            payPalRefund = await _payPalClient.RefundCaptureAsync(
                order.CaptureId,
                requested,
                currency,
                requestId,
                customId,
                note,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw PaymentHelpers.ToProviderException(ex, "refund");
        }

        if (string.IsNullOrWhiteSpace(payPalRefund.Id))
        {
            throw new PaymentProviderException("PayPal did not return a refund identifier.");
        }

        if (string.Equals(payPalRefund.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(payPalRefund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentProviderException(
                $"PayPal refund for order {orderId} returned status {payPalRefund.Status}.",
                422);
        }

        var refundAmount = payPalRefund.Amount > 0m ? PaymentHelpers.RoundMoney(payPalRefund.Amount) : requested;
        var refundCurrency = string.IsNullOrWhiteSpace(payPalRefund.Currency) ? currency : payPalRefund.Currency;

        if (order.RefundedAmount + refundAmount > (order.CapturedAmount ?? 0m))
        {
            throw new PaymentConflictException(
                $"Refund of {PaymentHelpers.FormatMoney(refundAmount)} would exceed the captured amount for order {orderId}.");
        }

        var refund = order.AddRefund(
            payPalRefund.Id,
            refundAmount,
            refundCurrency,
            payPalRefund.Status,
            key,
            note);

        await _orderRepository.UpdateAsync(order, cancellationToken);
        return MapRefund(order, refund, wasExisting: false);
    }

    public async Task<IReadOnlyList<OrderResult>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("An authenticated shopper is required.");
        }

        var orders = await _orderRepository.ListAsync(
            new CustomerOrdersWithPaymentDetailsSpecification(buyerId),
            cancellationToken);

        return orders.Select(MapOrder).ToList();
    }

    public async Task<ReconciliationReport> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from >= to)
        {
            throw new PaymentValidationException("'from' must be earlier than 'to'.");
        }

        var allTransactions = new List<PayPalTransaction>();
        var pagesFetched = 0;

        // PayPal transaction search supports at most 31 days per query. Split larger
        // ranges into contiguous chunks and fetch every page of every chunk.
        var chunkStart = from;
        while (chunkStart < to)
        {
            var maxChunkEnd = chunkStart.AddDays(31).AddSeconds(-1);
            var chunkEnd = maxChunkEnd < to ? maxChunkEnd : to;
            var page = 1;
            while (true)
            {
                PayPalTransactionSearchPage response;
                try
                {
                    response = await _payPalClient.SearchTransactionsAsync(
                        chunkStart,
                        chunkEnd,
                        page,
                        TransactionPageSize,
                        cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw PaymentHelpers.ToProviderException(ex, "transaction search");
                }

                pagesFetched++;
                allTransactions.AddRange(response.Transactions);

                if (response.TotalPages > 0)
                {
                    if (page >= response.TotalPages)
                    {
                        break;
                    }
                    page++;
                }
                else
                {
                    if (response.Transactions.Count < TransactionPageSize)
                    {
                        break;
                    }
                    page++;
                }

                if (page > 10000)
                {
                    break;
                }
            }

            chunkStart = chunkEnd.AddSeconds(1);
        }

        var orders = await _orderRepository.ListAsync(new AllOrdersWithPaymentDetailsSpecification(), cancellationToken);

        var byPayPalId = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        var byMarker = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);

        foreach (var order in orders)
        {
            AddId(byPayPalId, order.PayPalOrderId, order);
            AddId(byPayPalId, order.AuthorizationId, order);
            AddId(byPayPalId, order.CaptureId, order);
            foreach (var refund in order.Refunds)
            {
                AddId(byPayPalId, refund.PayPalRefundId, order);
            }
            byMarker[PaymentHelpers.OrderMarker(order.Id)] = order;
        }

        var matchedOrderIds = new HashSet<int>();
        var transactions = new List<ReconciliationTransaction>();

        foreach (var transaction in allTransactions)
        {
            var matchedOrder = MatchOrder(transaction, byPayPalId, byMarker);
            if (matchedOrder is not null)
            {
                matchedOrderIds.Add(matchedOrder.Id);
            }

            transactions.Add(new ReconciliationTransaction
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                ReferenceIdType = transaction.ReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                InitiationDate = transaction.InitiationDate,
                UpdatedDate = transaction.UpdatedDate,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                FeeAmount = transaction.FeeAmount,
                FeeCurrency = transaction.FeeCurrency,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                Subject = transaction.Subject,
                InstrumentType = transaction.InstrumentType,
                MatchedOrderId = matchedOrder?.Id,
                MatchStatus = matchedOrder is null ? "PayPalOnly" : "Matched"
            });
        }

        var reconciliationOrders = new List<ReconciliationOrder>();
        foreach (var order in orders)
        {
            var isPaymentOrder = !string.IsNullOrWhiteSpace(order.PayPalOrderId)
                || !string.IsNullOrWhiteSpace(order.AuthorizationId)
                || !string.IsNullOrWhiteSpace(order.CaptureId)
                || order.Refunds.Count > 0;

            if (!isPaymentOrder)
            {
                continue;
            }

            var matched = matchedOrderIds.Contains(order.Id);
            var inRange = IsOrderInRange(order, from, to);
            if (!matched && !inRange)
            {
                continue;
            }

            reconciliationOrders.Add(new ReconciliationOrder
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                Status = order.Status.ToString(),
                PaymentStatus = order.PaymentStatus.ToString(),
                Total = order.Total(),
                Currency = order.Currency,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId,
                CapturedAmount = order.CapturedAmount,
                RefundedAmount = order.RefundedAmount,
                AuthorizedAt = order.AuthorizedAt,
                CapturedAt = order.CapturedAt,
                CancelledAt = order.CancelledAt,
                FulfilledAt = order.FulfilledAt,
                PaymentUpdatedAt = order.PaymentUpdatedAt,
                RefundIds = order.Refunds.Select(r => r.PayPalRefundId).ToList(),
                MatchStatus = matched ? "Matched" : "EshopOnly"
            });
        }

        var unmatchedTransactions = transactions.Where(t => t.MatchStatus == "PayPalOnly").ToList();
        var unmatchedOrders = reconciliationOrders.Where(o => o.MatchStatus == "EshopOnly").ToList();

        return new ReconciliationReport
        {
            From = from,
            To = to,
            PayPalTransactions = transactions,
            EshopOrders = reconciliationOrders,
            UnmatchedPayPalTransactions = unmatchedTransactions,
            UnmatchedEshopOrders = unmatchedOrders,
            Summary = new ReconciliationSummary
            {
                PayPalTransactionCount = transactions.Count,
                MatchedTransactionCount = transactions.Count - unmatchedTransactions.Count,
                PayPalOnlyCount = unmatchedTransactions.Count,
                EshopOrderCount = reconciliationOrders.Count,
                MatchedOrderCount = reconciliationOrders.Count - unmatchedOrders.Count,
                EshopOnlyCount = unmatchedOrders.Count,
                PagesFetched = pagesFetched
            }
        };
    }

    private async Task<PayPalAuthorizationResult> RenewAuthorizationAsync(
        Order order,
        PayPalAuthorizationResult currentAuthorization,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        PayPalAuthorizationResult renewed;
        try
        {
            renewed = await _payPalClient.ReauthorizeAsync(
                currentAuthorization.Id,
                amount,
                currency,
                $"esw-reauth-{order.Id}-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            var message =
                $"Order {order.Id} cannot be fulfilled because PayPal authorization {currentAuthorization.Id} has expired and could not be renewed ({ex.IssueSummary()}; debug_id {ex.DebugId}). "
                + "The shopper must provide a new payment authorization or the order must be cancelled.";
            order.MarkPaymentFailed(message);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentConflictException(message);
        }

        if (renewed is null || string.IsNullOrWhiteSpace(renewed.Id))
        {
            renewed ??= new PayPalAuthorizationResult();
            renewed.Id = currentAuthorization.Id;
        }

        if (string.Equals(renewed.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(renewed.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            var message =
                $"Order {order.Id} cannot be fulfilled because PayPal could not renew authorization {currentAuthorization.Id} (status {renewed.Status}). "
                + "The shopper must provide a new payment authorization or the order must be cancelled.";
            order.MarkPaymentFailed(message);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            throw new PaymentConflictException(message);
        }

        order.UpdateAuthorization(
            string.IsNullOrWhiteSpace(renewed.Id) ? currentAuthorization.Id : renewed.Id,
            string.IsNullOrWhiteSpace(renewed.Status) ? "CREATED" : renewed.Status,
            renewed.ExpiresAt,
            renewed: true);
        await _orderRepository.UpdateAsync(order, cancellationToken);
        return renewed;
    }

    private async Task<bool> TrySyncCapturedOrderAsync(Order order, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            return false;
        }

        try
        {
            var payPalOrder = await _payPalClient.GetOrderAsync(order.PayPalOrderId, cancellationToken);
            var capture = payPalOrder?.Capture;
            if (capture is null || string.IsNullOrWhiteSpace(capture.Id))
            {
                return false;
            }

            order.MarkFulfilled(
                capture.Id,
                capture.Status,
                PaymentHelpers.RoundMoney(capture.Amount),
                capture.PayPalFee,
                capture.NetAmount,
                capture.CreateTime ?? DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return true;
        }
        catch (PayPalApiException)
        {
            return false;
        }
    }

    private static bool IsStale(Order order, PayPalAuthorizationResult authorization)
    {
        var now = DateTimeOffset.UtcNow;
        if (authorization.ExpiresAt.HasValue && authorization.ExpiresAt.Value <= now)
        {
            return true;
        }

        var created = authorization.CreateTime ?? order.AuthorizedAt;
        if (created.HasValue && now >= created.Value.Add(HonorPeriod))
        {
            return true;
        }

        return false;
    }

    private static Order? MatchOrder(
        PayPalTransaction transaction,
        Dictionary<string, Order> byPayPalId,
        Dictionary<string, Order> byMarker)
    {
        if (!string.IsNullOrWhiteSpace(transaction.TransactionId)
            && byPayPalId.TryGetValue(transaction.TransactionId, out var order))
        {
            return order;
        }

        if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId)
            && byPayPalId.TryGetValue(transaction.PayPalReferenceId, out order))
        {
            return order;
        }

        foreach (var candidate in new[] { transaction.InvoiceId, transaction.CustomField })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (byMarker.TryGetValue(candidate, out order))
            {
                return order;
            }

            if (candidate.StartsWith("ESW-ORD-", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = candidate[8..];
                var dashIndex = suffix.IndexOf('-');
                if (dashIndex > 0)
                {
                    suffix = suffix[..dashIndex];
                }
                if (int.TryParse(suffix, out var parsedOrderId)
                    && byMarker.TryGetValue(PaymentHelpers.OrderMarker(parsedOrderId), out order))
                {
                    return order;
                }
            }
        }

        return null;
    }

    private static bool IsOrderInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        bool InRange(DateTimeOffset? value) => value.HasValue && value.Value >= from && value.Value <= to;

        if (InRange(order.OrderDate)
            || InRange(order.AuthorizedAt)
            || InRange(order.CapturedAt)
            || InRange(order.CancelledAt)
            || InRange(order.FulfilledAt)
            || InRange(order.PaymentUpdatedAt))
        {
            return true;
        }

        return order.Refunds.Any(r => InRange(r.CreatedAt));
    }

    private static void AddId(Dictionary<string, Order> map, string? id, Order order)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            map[id] = order;
        }
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _orderRepository.FirstOrDefaultAsync(new OrderWithPaymentDetailsByIdSpec(orderId), cancellationToken);
    }

    private string RequireCurrency()
    {
        if (string.IsNullOrWhiteSpace(_payPalSettings.Currency))
        {
            throw new PaymentValidationException("PayPal currency is not configured (PayPal:Currency).");
        }

        return _payPalSettings.Currency.Trim().ToUpperInvariant();
    }

    private static Address BuildAddress(ShippingAddressInput? input)
    {
        string Pick(string? value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        return new Address(
            Pick(input?.Street, "Not provided"),
            Pick(input?.City, "Not provided"),
            Pick(input?.State, "NA"),
            Pick(input?.Country, "US"),
            Pick(input?.ZipCode, "00000"));
    }

    private static OrderResult MapOrder(Order order)
    {
        return new OrderResult
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = PaymentHelpers.RoundMoney(order.Total()),
            Currency = order.Currency,
            OrderDate = order.OrderDate,
            ShipToAddress = new ShippingAddressResult
            {
                Street = order.ShipToAddress.Street,
                City = order.ShipToAddress.City,
                State = order.ShipToAddress.State,
                Country = order.ShipToAddress.Country,
                ZipCode = order.ShipToAddress.ZipCode
            },
            Items = order.OrderItems.Select(i => new OrderItemResult
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                PictureUri = i.ItemOrdered.PictureUri,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAt = order.AuthorizedAt,
            PaymentMethodId = order.PaymentMethodId,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            CapturedAt = order.CapturedAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.RemainingRefundableAmount(),
            Refunds = order.Refunds.Select(r => new RefundResult
            {
                RefundId = r.PayPalRefundId,
                OrderId = order.Id,
                CaptureId = order.CaptureId ?? string.Empty,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                Note = r.Note,
                TotalRefundedAmount = order.RefundedAmount,
                RemainingRefundableAmount = order.RemainingRefundableAmount(),
                PaymentStatus = order.PaymentStatus.ToString(),
                CreatedAt = r.CreatedAt
            }).ToList(),
            PaymentUpdatedAt = order.PaymentUpdatedAt,
            LastPaymentError = order.LastPaymentError
        };
    }

    private static RefundResult MapRefund(Order order, PaymentRefund refund, bool wasExisting)
    {
        return new RefundResult
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            CaptureId = order.CaptureId ?? string.Empty,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Note = refund.Note,
            TotalRefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.RemainingRefundableAmount(),
            PaymentStatus = order.PaymentStatus.ToString(),
            CreatedAt = refund.CreatedAt,
            WasExisting = wasExisting
        };
    }
}
