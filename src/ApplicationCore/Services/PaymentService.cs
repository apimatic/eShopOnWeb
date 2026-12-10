using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class PaymentService : IPaymentService
{
    private static readonly JsonSerializerOptions ClaimJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<CatalogItem> _catalogItemRepository;
    private readonly IRepository<Payment> _paymentRepository;
    private readonly IRepository<RefundRecord> _refundRepository;
    private readonly IRepository<SavedCard> _savedCardRepository;
    private readonly IPaymentGateway _gateway;
    private readonly IPaymentClaimStore _claimStore;
    private readonly PayPalSettings _settings;
    private readonly IAppLogger<PaymentService> _logger;

    public PaymentService(
        IRepository<Order> orderRepository,
        IRepository<CatalogItem> catalogItemRepository,
        IRepository<Payment> paymentRepository,
        IRepository<RefundRecord> refundRepository,
        IRepository<SavedCard> savedCardRepository,
        IPaymentGateway gateway,
        IPaymentClaimStore claimStore,
        PayPalSettings settings,
        IAppLogger<PaymentService> logger)
    {
        _orderRepository = orderRepository;
        _catalogItemRepository = catalogItemRepository;
        _paymentRepository = paymentRepository;
        _refundRepository = refundRepository;
        _savedCardRepository = savedCardRepository;
        _gateway = gateway;
        _claimStore = claimStore;
        _settings = settings;
        _logger = logger;
    }

    public async Task<int> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItem> items,
        ShippingAddressInput? shippingAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ArgumentException("A buyer identity is required.", nameof(buyerId));
        }

        if (items is null || items.Count == 0)
        {
            throw new ArgumentException("At least one order item is required.", nameof(items));
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new ArgumentException("Every order item quantity must be greater than zero.", nameof(items));
        }

        var currency = RequireCurrency();

        var catalogItemIds = items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalogItems = await _catalogItemRepository.ListAsync(
            new CatalogItemsSpecification(catalogItemIds),
            cancellationToken);

        var missing = catalogItemIds.Except(catalogItems.Select(i => i.Id)).ToArray();
        if (missing.Length > 0)
        {
            throw new KeyNotFoundException($"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requested in items)
        {
            var catalogItem = catalogItems.Single(i => i.Id == requested.CatalogItemId);
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, catalogItem.PictureUri);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, requested.Quantity));
        }

        var address = BuildAddress(shippingAddress);
        var order = new Order(buyerId, address, orderItems);
        order = await _orderRepository.AddAsync(order, cancellationToken);

        var payment = new Payment(order.Id, buyerId, currency, order.Total());
        await _paymentRepository.AddAsync(payment, cancellationToken);

        _logger.LogInformation("Created order {OrderId} for {BuyerId} awaiting payment of {Amount} {Currency}.",
            order.Id, buyerId, order.Total(), currency);

        return order.Id;
    }

    public async Task<PaymentStateDto> PayAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken)
    {
        var hasCard = command.Card is not null;
        var hasSavedCard = command.PaymentMethodId.HasValue;
        if (hasCard == hasSavedCard)
        {
            throw new ArgumentException("Supply either card details or a saved payment method, but not both.");
        }

        var order = await GetOrderForBuyerAsync(buyerId, orderId, cancellationToken);
        var payment = await GetPaymentAsync(orderId, cancellationToken);

        if (order.Status == OrderStatus.Authorized)
        {
            return ToState(order, payment);
        }

        if (order.Status != OrderStatus.AwaitingPayment)
        {
            throw new InvalidOperationException($"Order {orderId} cannot be paid from status {order.Status}.");
        }

        SavedCard? savedCard = null;
        if (hasSavedCard)
        {
            savedCard = await _savedCardRepository.FirstOrDefaultAsync(
                new SavedCardByBuyerAndIdSpecification(buyerId, command.PaymentMethodId!.Value),
                cancellationToken);

            if (savedCard is null)
            {
                throw new KeyNotFoundException("Saved payment method not found.");
            }
        }

        var claimKey = $"pay:{orderId}";
        if (!await _claimStore.TryClaimAsync(claimKey, "authorize", orderId, cancellationToken))
        {
            return await ResolveExistingClaimAsync<PaymentStateDto>(claimKey, cancellationToken);
        }

        try
        {
            var result = await _gateway.AuthorizeAsync(
                order.Id,
                payment.RequestKey,
                order.Total(),
                RequireCurrency(),
                command.Card,
                savedCard?.VaultId,
                cancellationToken);

            payment.RecordAuthorization(
                result.PayPalOrderId,
                result.AuthorizationId,
                result.Status,
                result.ExpiresAt,
                savedCard?.Id);

            order.MarkAuthorized();

            await _paymentRepository.UpdateAsync(payment, cancellationToken);
            await _orderRepository.UpdateAsync(order, cancellationToken);

            var state = ToState(order, payment);
            await _claimStore.CompleteAsync(claimKey, Serialize(state), cancellationToken);

            _logger.LogInformation(
                "Authorized order {OrderId}: authorization {AuthorizationId}, amount {Amount} {Currency}.",
                orderId, result.AuthorizationId, order.Total(), payment.Currency);

            return state;
        }
        catch
        {
            await _claimStore.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    public async Task<PaymentStateDto> FulfilAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(orderId, cancellationToken);
        var payment = await GetPaymentAsync(orderId, cancellationToken);

        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
        {
            return ToState(order, payment);
        }

        if (order.Status != OrderStatus.Authorized)
        {
            throw new InvalidOperationException($"Order {orderId} cannot be fulfilled from status {order.Status}.");
        }

        if (string.IsNullOrWhiteSpace(payment.AuthorizationId) || string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            throw new InvalidOperationException($"Order {orderId} has no PayPal authorization to capture.");
        }

        var claimKey = $"capture:{orderId}";
        if (!await _claimStore.TryClaimAsync(claimKey, "capture", orderId, cancellationToken))
        {
            return await ResolveExistingClaimAsync<PaymentStateDto>(claimKey, cancellationToken);
        }

        try
        {
            var capture = await CaptureWithRenewalAsync(order, payment, cancellationToken);

            payment.RecordCapture(
                capture.CaptureId,
                capture.Status,
                capture.CapturedAmount,
                capture.PayPalFee,
                capture.NetAmount);
            order.MarkFulfilled();

            await _paymentRepository.UpdateAsync(payment, cancellationToken);
            await _orderRepository.UpdateAsync(order, cancellationToken);

            var state = ToState(order, payment);
            await _claimStore.CompleteAsync(claimKey, Serialize(state), cancellationToken);

            _logger.LogInformation(
                "Captured order {OrderId}: capture {CaptureId}, amount {Amount}, fee {Fee}, net {Net} {Currency}.",
                orderId, capture.CaptureId, capture.CapturedAmount, capture.PayPalFee, capture.NetAmount,
                payment.Currency);

            return state;
        }
        catch
        {
            await _claimStore.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    public async Task<PaymentStateDto> CancelAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(orderId, cancellationToken);
        var payment = await GetPaymentAsync(orderId, cancellationToken);

        if (order.Status == OrderStatus.Cancelled)
        {
            return ToState(order, payment);
        }

        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
        {
            throw new InvalidOperationException(
                $"Order {orderId} cannot be cancelled after fulfilment. Use the refunds endpoint instead.");
        }

        if (order.Status == OrderStatus.AwaitingPayment)
        {
            order.MarkCancelled();
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return ToState(order, payment);
        }

        if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            throw new InvalidOperationException($"Order {orderId} has no PayPal authorization to void.");
        }

        var claimKey = $"void:{orderId}";
        if (!await _claimStore.TryClaimAsync(claimKey, "void", orderId, cancellationToken))
        {
            return await ResolveExistingClaimAsync<PaymentStateDto>(claimKey, cancellationToken);
        }

        try
        {
            var result = await _gateway.VoidAsync(payment.AuthorizationId, cancellationToken);
            payment.RecordVoid(result.Status);
            order.MarkCancelled();

            await _paymentRepository.UpdateAsync(payment, cancellationToken);
            await _orderRepository.UpdateAsync(order, cancellationToken);

            var state = ToState(order, payment);
            await _claimStore.CompleteAsync(claimKey, Serialize(state), cancellationToken);

            _logger.LogInformation("Voided authorization {AuthorizationId} for order {OrderId}.",
                payment.AuthorizationId, orderId);

            return state;
        }
        catch
        {
            await _claimStore.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    public async Task<RefundDto> RefundAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("An idempotency key is required for refunds.", nameof(idempotencyKey));
        }

        var order = await GetOrderForBuyerAsync(buyerId, orderId, cancellationToken);
        var payment = await GetPaymentAsync(orderId, cancellationToken);

        if (order.Status is not OrderStatus.Fulfilled and not OrderStatus.PartiallyRefunded and not OrderStatus.Refunded)
        {
            throw new InvalidOperationException(
                $"Order {orderId} cannot be refunded from status {order.Status}. Only fulfilled orders can be refunded.");
        }

        if (string.IsNullOrWhiteSpace(payment.CaptureId) || payment.CapturedAmount is null)
        {
            throw new InvalidOperationException($"Order {orderId} has no captured payment to refund.");
        }

        var existing = await _refundRepository.FirstOrDefaultAsync(
            new RefundByIdempotencyKeySpecification(idempotencyKey),
            cancellationToken);
        if (existing is not null)
        {
            return ToRefund(existing);
        }

        var refunds = await _refundRepository.ListAsync(
            new RefundsByPaymentIdSpecification(payment.Id),
            cancellationToken);

        var alreadyRefunded = refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);

        var remaining = payment.CapturedAmount.Value - alreadyRefunded;
        var requested = amount ?? remaining;

        if (requested <= 0m)
        {
            throw new ArgumentException("Refund amount must be greater than zero.");
        }

        if (requested > remaining)
        {
            throw new InvalidOperationException(
                $"Refund amount {requested} {payment.Currency} exceeds the remaining refundable amount " +
                $"{remaining} {payment.Currency} of the captured {payment.CapturedAmount.Value} {payment.Currency}.");
        }

        var claimKey = $"refund:{orderId}:{idempotencyKey}";
        if (!await _claimStore.TryClaimAsync(claimKey, "refund", orderId, cancellationToken))
        {
            return await ResolveExistingClaimAsync<RefundDto>(claimKey, cancellationToken);
        }

        try
        {
            var result = await _gateway.RefundAsync(
                payment.CaptureId,
                requested,
                payment.Currency,
                idempotencyKey,
                cancellationToken);

            var refund = new RefundRecord(payment.Id, orderId, idempotencyKey, result.Amount, payment.Currency);
            refund.RecordResult(result.RefundId, result.Status);
            await _refundRepository.AddAsync(refund, cancellationToken);

            payment.RecordRefund(result.Amount);
            order.MarkRefunded(payment.RefundedAmount, payment.CapturedAmount.Value);

            await _paymentRepository.UpdateAsync(payment, cancellationToken);
            await _orderRepository.UpdateAsync(order, cancellationToken);

            var dto = ToRefund(refund);
            await _claimStore.CompleteAsync(claimKey, Serialize(dto), cancellationToken);

            _logger.LogInformation(
                "Refunded order {OrderId}: refund {RefundId}, amount {Amount} {Currency}, status {Status}.",
                orderId, result.RefundId, result.Amount, payment.Currency, result.Status);

            return dto;
        }
        catch
        {
            await _claimStore.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<OrderSummaryDto>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken)
    {
        var orders = await _orderRepository.ListAsync(
            new CustomerOrdersWithItemsSpecification(buyerId),
            cancellationToken);

        var payments = await _paymentRepository.ListAsync(
            new PaymentsByBuyerSpecification(buyerId),
            cancellationToken);

        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);

        return orders
            .OrderByDescending(o => o.Id)
            .Select(order =>
            {
                paymentsByOrder.TryGetValue(order.Id, out var payment);
                return new OrderSummaryDto(
                    order.Id,
                    order.OrderDate,
                    order.Total(),
                    order.Status.ToString(),
                    order.OrderItems.Sum(i => i.Units),
                    payment is null ? null : ToState(order, payment));
            })
            .ToList();
    }

    public async Task<SavedCardDto> SaveCardAsync(
        string buyerId,
        CardPaymentDetails card,
        CancellationToken cancellationToken)
    {
        if (card is null || string.IsNullOrWhiteSpace(card.Number))
        {
            throw new ArgumentException("Card details are required.");
        }

        var result = await _gateway.SaveCardAsync(buyerId, card, cancellationToken);

        var savedCard = new SavedCard(buyerId, result.VaultId, result.Brand, result.Last4, result.Expiry);
        savedCard = await _savedCardRepository.AddAsync(savedCard, cancellationToken);

        _logger.LogInformation("Saved card {PaymentMethodId} for {BuyerId} ending {Last4}.",
            savedCard.Id, buyerId, result.Last4);

        return ToSavedCard(savedCard);
    }

    public async Task<IReadOnlyList<SavedCardDto>> GetSavedCardsAsync(
        string buyerId,
        CancellationToken cancellationToken)
    {
        var cards = await _savedCardRepository.ListAsync(
            new SavedCardsByBuyerSpecification(buyerId),
            cancellationToken);

        return cards.Select(ToSavedCard).ToList();
    }

    public async Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var card = await _savedCardRepository.FirstOrDefaultAsync(
            new SavedCardByBuyerAndIdSpecification(buyerId, paymentMethodId),
            cancellationToken);

        if (card is null)
        {
            throw new KeyNotFoundException("Saved payment method not found.");
        }

        await _gateway.DeleteSavedCardAsync(card.VaultId, cancellationToken);
        await _savedCardRepository.DeleteAsync(card, cancellationToken);

        _logger.LogInformation("Deleted saved card {PaymentMethodId} for {BuyerId}.", paymentMethodId, buyerId);
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw new ArgumentException("The reconciliation end must be on or after the start.");
        }

        var currency = RequireCurrency();
        var search = await _gateway.SearchTransactionsAsync(from, to, currency, cancellationToken);

        var payments = await _paymentRepository.ListAsync(cancellationToken);
        var refunds = await _refundRepository.ListAsync(cancellationToken);

        var paymentByCapture = payments
            .Where(p => !string.IsNullOrWhiteSpace(p.CaptureId))
            .ToDictionary(p => p.CaptureId!, p => p);
        var paymentByAuthorization = payments
            .Where(p => !string.IsNullOrWhiteSpace(p.AuthorizationId))
            .ToDictionary(p => p.AuthorizationId!, p => p);
        var paymentByPayPalOrder = payments
            .Where(p => !string.IsNullOrWhiteSpace(p.PayPalOrderId))
            .ToDictionary(p => p.PayPalOrderId!, p => p);
        var paymentByOrderId = payments.ToDictionary(p => p.OrderId, p => p);
        var refundByRefundId = refunds
            .Where(r => !string.IsNullOrWhiteSpace(r.PayPalRefundId))
            .ToDictionary(r => r.PayPalRefundId!, r => r);
        var refundByKey = refunds.ToDictionary(r => r.IdempotencyKey, r => r);

        var items = new List<ReconciliationItem>();
        var matchedOrderIds = new HashSet<int>();

        foreach (var transaction in search.Transactions)
        {
            var matchedOrderId = MatchOrderId(
                transaction,
                paymentByCapture,
                paymentByAuthorization,
                paymentByPayPalOrder,
                paymentByOrderId,
                refundByRefundId,
                refundByKey);

            if (matchedOrderId.HasValue)
            {
                matchedOrderIds.Add(matchedOrderId.Value);
            }

            items.Add(new ReconciliationItem(
                transaction.TransactionId,
                transaction.ReferenceId,
                transaction.EventCode,
                transaction.Status,
                transaction.Amount,
                transaction.Fee,
                transaction.Currency,
                transaction.InitiatedAt,
                matchedOrderId,
                matchedOrderId.HasValue ? "MATCHED" : "PAYPAL_ONLY"));
        }

        foreach (var payment in payments)
        {
            if (payment.CreatedAt < from || payment.CreatedAt > to)
            {
                continue;
            }

            // PayPal transaction reporting lags live activity by up to three hours.
            // Do not flag a payment the report may simply not have caught up with yet.
            if (payment.CreatedAt > DateTimeOffset.UtcNow.AddHours(-3))
            {
                continue;
            }

            if (payment.Status is PaymentStatus.Pending or PaymentStatus.Failed or PaymentStatus.Voided)
            {
                continue;
            }

            if (matchedOrderIds.Contains(payment.OrderId))
            {
                continue;
            }

            items.Add(new ReconciliationItem(
                payment.CaptureId,
                payment.AuthorizationId ?? payment.PayPalOrderId,
                null,
                payment.Status.ToString(),
                payment.CapturedAmount ?? payment.AuthorizedAmount,
                0m,
                payment.Currency,
                payment.CreatedAt,
                payment.OrderId,
                "ESHOP_ONLY"));
        }

        return new ReconciliationReport(
            from,
            to,
            currency,
            search.PagesRead,
            search.TotalPages,
            search.Truncated,
            items);
    }

    private async Task<CaptureResult> CaptureWithRenewalAsync(
        Order order,
        Payment payment,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _gateway.CaptureAsync(
                payment.PayPalOrderId!,
                payment.AuthorizationId!,
                payment.AuthorizedAmount,
                payment.Currency,
                cancellationToken);
        }
        catch (PaymentProviderException ex) when (IsStaleAuthorization(ex))
        {
            _logger.LogWarning(
                "Authorization {AuthorizationId} for order {OrderId} is stale ({Code}); attempting renewal.",
                payment.AuthorizationId, order.Id, ex.ProviderCode);

            ReauthorizeResult renewed;
            try
            {
                renewed = await _gateway.ReauthorizeAsync(
                    payment.AuthorizationId!,
                    payment.AuthorizedAmount,
                    payment.Currency,
                    cancellationToken);
            }
            catch (PaymentProviderException renewalEx)
            {
                throw new PaymentProviderException(
                    $"The authorization for order {order.Id} expired and could not be renewed " +
                    $"({renewalEx.ProviderCode ?? renewalEx.Message}). Create a new order and pay it again.",
                    renewalEx.StatusCode,
                    renewalEx.ProviderCode,
                    renewalEx.DebugId,
                    innerException: renewalEx);
            }

            payment.RecordReauthorization(renewed.AuthorizationId, renewed.Status, renewed.ExpiresAt);
            await _paymentRepository.UpdateAsync(payment, cancellationToken);

            return await _gateway.CaptureAsync(
                payment.PayPalOrderId!,
                renewed.AuthorizationId,
                payment.AuthorizedAmount,
                payment.Currency,
                cancellationToken);
        }
    }

    private static bool IsStaleAuthorization(PaymentProviderException exception)
    {
        var code = exception.ProviderCode ?? string.Empty;
        return code.Contains("AUTHORIZATION_EXPIRED", StringComparison.OrdinalIgnoreCase)
               || code.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static int? MatchOrderId(
        PayPalTransaction transaction,
        IReadOnlyDictionary<string, Payment> paymentByCapture,
        IReadOnlyDictionary<string, Payment> paymentByAuthorization,
        IReadOnlyDictionary<string, Payment> paymentByPayPalOrder,
        IReadOnlyDictionary<int, Payment> paymentByOrderId,
        IReadOnlyDictionary<string, RefundRecord> refundByRefundId,
        IReadOnlyDictionary<string, RefundRecord> refundByKey)
    {
        if (!string.IsNullOrWhiteSpace(transaction.TransactionId))
        {
            if (paymentByCapture.TryGetValue(transaction.TransactionId, out var capturePayment))
            {
                return capturePayment.OrderId;
            }

            if (refundByRefundId.TryGetValue(transaction.TransactionId, out var refund))
            {
                return refund.OrderId;
            }
        }

        if (!string.IsNullOrWhiteSpace(transaction.ReferenceId))
        {
            if (paymentByCapture.TryGetValue(transaction.ReferenceId, out var capturePayment))
            {
                return capturePayment.OrderId;
            }

            if (paymentByAuthorization.TryGetValue(transaction.ReferenceId, out var authorizationPayment))
            {
                return authorizationPayment.OrderId;
            }

            if (paymentByPayPalOrder.TryGetValue(transaction.ReferenceId, out var orderPayment))
            {
                return orderPayment.OrderId;
            }
        }

        if (!string.IsNullOrWhiteSpace(transaction.CustomId))
        {
            if (refundByKey.TryGetValue(transaction.CustomId, out var refund))
            {
                return refund.OrderId;
            }

            if (int.TryParse(transaction.CustomId, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var customOrderId)
                && paymentByOrderId.ContainsKey(customOrderId))
            {
                return customOrderId;
            }
        }

        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId))
        {
            const string orderPrefix = "ESHOP-";
            if (transaction.InvoiceId.StartsWith(orderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var remainder = transaction.InvoiceId[orderPrefix.Length..];
                var separator = remainder.IndexOf('-');
                var orderPart = separator >= 0 ? remainder[..separator] : remainder;

                if (int.TryParse(orderPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var invoiceOrderId)
                    && paymentByOrderId.ContainsKey(invoiceOrderId))
                {
                    return invoiceOrderId;
                }
            }
        }

        return null;
    }

    private async Task<T> ResolveExistingClaimAsync<T>(string claimKey, CancellationToken cancellationToken)
    {
        var json = await _claimStore.GetResultAsync(claimKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new PaymentConflictException("This payment operation is already in progress. Retry shortly.");
        }

        var result = JsonSerializer.Deserialize<T>(json, ClaimJsonOptions);
        if (result is null)
        {
            throw new PaymentConflictException("This payment operation is already in progress. Retry shortly.");
        }

        return result;
    }

    private async Task<Order> GetOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await _orderRepository.FirstOrDefaultAsync(
            new OrderWithItemsByIdSpec(orderId),
            cancellationToken);

        if (order is null)
        {
            throw new KeyNotFoundException($"Order {orderId} was not found.");
        }

        return order;
    }

    private async Task<Order> GetOrderForBuyerAsync(string buyerId, int orderId, CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(orderId, cancellationToken);
        if (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            // Do not reveal that another shopper's order exists.
            throw new KeyNotFoundException($"Order {orderId} was not found.");
        }

        return order;
    }

    private async Task<Payment> GetPaymentAsync(int orderId, CancellationToken cancellationToken)
    {
        var payment = await _paymentRepository.FirstOrDefaultAsync(
            new PaymentByOrderIdSpecification(orderId),
            cancellationToken);

        if (payment is null)
        {
            throw new KeyNotFoundException($"Payment for order {orderId} was not found.");
        }

        return payment;
    }

    private string RequireCurrency()
    {
        if (string.IsNullOrWhiteSpace(_settings.Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        }

        return _settings.Currency;
    }

    private static Address BuildAddress(ShippingAddressInput? input)
    {
        if (input is null)
        {
            return new Address("N/A", "N/A", "N/A", "US", "00000");
        }

        return new Address(
            string.IsNullOrWhiteSpace(input.Street) ? "N/A" : input.Street!,
            string.IsNullOrWhiteSpace(input.City) ? "N/A" : input.City!,
            string.IsNullOrWhiteSpace(input.State) ? "N/A" : input.State!,
            string.IsNullOrWhiteSpace(input.Country) ? "US" : input.Country!,
            string.IsNullOrWhiteSpace(input.ZipCode) ? "00000" : input.ZipCode!);
    }

    private static PaymentStateDto ToState(Order order, Payment payment)
    {
        return new PaymentStateDto(
            order.Id,
            order.Status.ToString(),
            payment.Status.ToString(),
            payment.Currency,
            order.Total(),
            payment.PayPalOrderId,
            payment.AuthorizationId,
            payment.AuthorizationStatus,
            payment.AuthorizationExpiresAt,
            payment.CaptureId,
            payment.CaptureStatus,
            payment.CapturedAmount,
            payment.PayPalFee,
            payment.NetAmount,
            payment.RefundedAmount);
    }

    private static RefundDto ToRefund(RefundRecord refund)
    {
        return new RefundDto(
            refund.OrderId,
            refund.PayPalRefundId ?? string.Empty,
            refund.Amount,
            refund.Currency,
            refund.Status);
    }

    private static SavedCardDto ToSavedCard(SavedCard card)
    {
        return new SavedCardDto(card.Id, card.Brand, card.Last4, card.Expiry);
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, ClaimJsonOptions);
}
