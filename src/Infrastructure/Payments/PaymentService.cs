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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private const string DefaultShippingCountry = "US";
    private const string DefaultBillingCountry = "US";

    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly PayPalOptions _options;
    private readonly IUriComposer _uriComposer;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext db,
        IPayPalClient payPal,
        PayPalOptions options,
        IUriComposer uriComposer,
        KeyedLock locks,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _options = options;
        _uriComposer = uriComposer;
        _locks = locks;
        _logger = logger;
    }

    public async Task<OrderDto> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderItemInput> items,
        ShippingAddressInput? shippingAddress,
        CancellationToken cancellationToken = default)
    {
        buyerId = RequireBuyerId(buyerId);

        if (items is null || items.Count == 0)
        {
            throw new PaymentException(400, "At least one order item is required.");
        }

        var groupedItems = new Dictionary<int, int>();
        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentException(400, "Catalog item ids must be positive.");
            }

            if (item.Quantity <= 0)
            {
                throw new PaymentException(400, "Item quantities must be positive.");
            }

            if (groupedItems.ContainsKey(item.CatalogItemId))
            {
                groupedItems[item.CatalogItemId] += item.Quantity;
            }
            else
            {
                groupedItems[item.CatalogItemId] = item.Quantity;
            }
        }

        var catalogIds = groupedItems.Keys.ToArray();
        var catalogItems = await _db.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var catalogById = catalogItems.ToDictionary(c => c.Id);

        foreach (var catalogId in catalogIds)
        {
            if (!catalogById.ContainsKey(catalogId))
            {
                throw new PaymentException(404, $"Catalog item {catalogId} was not found.");
            }
        }

        var orderItems = new List<OrderItem>();
        foreach (var pair in groupedItems)
        {
            var catalogItem = catalogById[pair.Key];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images\\products\\eCatalog-item-default.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var orderedItem = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(orderedItem, catalogItem.Price, pair.Value));
        }

        var address = BuildAddress(shippingAddress);
        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        return MapOrder(order, Array.Empty<OrderRefund>(), GetCurrency());
    }

    public async Task<OrderDto> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken = default)
    {
        buyerId = RequireBuyerId(buyerId);

        using var orderLock = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentException(404, "Order not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Captured
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            return await MapOrderWithRefundsAsync(order, cancellationToken);
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled
            || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
        {
            throw new PaymentException(409, "Order has been cancelled and cannot be paid.");
        }

        if (command is null)
        {
            throw new PaymentException(400, "Payment details are required.");
        }

        if (command.Card is not null && command.PaymentMethodId.HasValue)
        {
            throw new PaymentException(400, "Provide either card details or paymentMethodId, not both.");
        }

        if (command.Card is null && !command.PaymentMethodId.HasValue)
        {
            throw new PaymentException(400, "Provide card details or paymentMethodId to pay for the order.");
        }

        PayPalCardDetails? card = null;
        int? paymentMethodId = null;
        string? vaultId = null;

        if (command.PaymentMethodId.HasValue)
        {
            var method = await _db.PaymentMethods.FirstOrDefaultAsync(
                p => p.Id == command.PaymentMethodId.Value && p.OwnerId == buyerId,
                cancellationToken);

            if (method is null)
            {
                throw new PaymentException(404, "Saved payment method not found.");
            }

            if (string.IsNullOrWhiteSpace(method.CardId))
            {
                throw new PaymentException(409, "Saved payment method is no longer usable.");
            }

            paymentMethodId = method.Id;
            vaultId = method.CardId;
        }
        else
        {
            card = NormalizeCard(command.Card!);
        }

        var amount = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (amount <= 0m)
        {
            throw new PaymentException(400, "Order total must be positive before payment.");
        }

        var currency = GetCurrency();
        var attempt = order.BeginPaymentAttempt();
        await _db.SaveChangesAsync(cancellationToken);

        var paymentReference = string.IsNullOrWhiteSpace(order.PaymentReference)
            ? $"eshop-order-{order.Id}"
            : order.PaymentReference;

        var payPalOrderRequest = new PayPalOrderRequest
        {
            Amount = amount,
            Currency = currency,
            CustomId = paymentReference,
            InvoiceId = string.Empty,
            Description = $"eShopOnWeb order {order.Id}",
            Card = card,
            VaultId = vaultId
        };

        var requestId = $"eshop-order-{order.Id}-pay-{attempt}-{Guid.NewGuid():N}";
        var authorization = await _payPal.CreateOrderAndAuthorizeAsync(
            payPalOrderRequest,
            requestId,
            cancellationToken);

        var authorizedAmount = Math.Round(authorization.Amount, 2, MidpointRounding.AwayFromZero);
        if (authorizedAmount != amount)
        {
            throw new PaymentException(
                502,
                $"PayPal authorized {authorizedAmount.ToString("0.00", CultureInfo.InvariantCulture)} {authorization.Currency} but the order total is {amount.ToString("0.00", CultureInfo.InvariantCulture)} {currency}.");
        }

        order.RecordAuthorization(
            authorization.PayPalOrderId,
            authorization.AuthorizationId,
            authorization.AuthorizationStatus,
            authorization.CreateTime,
            authorization.ExpirationTime,
            authorization.Currency,
            paymentMethodId);

        await _db.SaveChangesAsync(cancellationToken);
        return await MapOrderWithRefundsAsync(order, cancellationToken);
    }

    public async Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.");
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled
            || (order.PaymentStatus is OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded
                && !string.IsNullOrWhiteSpace(order.PayPalCaptureId)))
        {
            return await MapOrderWithRefundsAsync(order, cancellationToken);
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled
            || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
        {
            throw new PaymentException(409, "Cannot fulfil a cancelled order.");
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized
            || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(409, "Order has not been authorized. Pay for the order before fulfilment.");
        }

        var authorizationStatus = order.PayPalAuthorizationStatus ?? "CREATED";
        if (!string.Equals(authorizationStatus, "CREATED", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(authorizationStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentException(
                409,
                $"PayPal authorization is {authorizationStatus} and cannot be captured. The shopper must authorize a new payment.");
        }

        var currency = order.Currency ?? GetCurrency();
        var amount = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var now = DateTimeOffset.UtcNow;
        var renewed = false;

        if (order.PayPalAuthorizationExpirationTime.HasValue
            && now >= order.PayPalAuthorizationExpirationTime.Value)
        {
            throw new PaymentException(
                409,
                "PayPal authorization has expired and can no longer be renewed. The shopper must authorize a new payment before fulfilment.");
        }

        if (order.PayPalAuthorizationCreateTime.HasValue
            && now >= order.PayPalAuthorizationCreateTime.Value.AddDays(3))
        {
            await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
            renewed = true;
        }

        var captureAttempt = order.BeginCaptureAttempt();
        await _db.SaveChangesAsync(cancellationToken);

        PayPalCaptureResult capture;
        try
        {
            capture = await _payPal.CaptureAuthorizationAsync(
                order.PayPalAuthorizationId!,
                amount,
                currency,
                string.Empty,
                $"eshop-order-{order.Id}-capture-{captureAttempt}-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (!renewed && IsStaleAuthorizationError(ex))
        {
            await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
            renewed = true;
            captureAttempt = order.BeginCaptureAttempt();
            await _db.SaveChangesAsync(cancellationToken);
            capture = await _payPal.CaptureAuthorizationAsync(
                order.PayPalAuthorizationId!,
                amount,
                currency,
                string.Empty,
                $"eshop-order-{order.Id}-capture-{captureAttempt}-{Guid.NewGuid():N}",
                cancellationToken);
        }

        if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentException(
                409,
                $"PayPal capture finished with status {capture.Status}; the order was not marked fulfilled.");
        }

        order.RecordCapture(
            capture.CaptureId,
            capture.Status,
            capture.Amount,
            capture.PayPalFee,
            capture.NetAmount,
            capture.Currency);

        await _db.SaveChangesAsync(cancellationToken);
        return await MapOrderWithRefundsAsync(order, cancellationToken);
    }

    public async Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "Order not found.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled
            || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
        {
            return await MapOrderWithRefundsAsync(order, cancellationToken);
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled
            || order.PaymentStatus is OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
        {
            throw new PaymentException(409, "Cannot cancel an order after fulfilment. Use the refunds endpoint instead.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment
            || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            order.RecordVoid();
            await _db.SaveChangesAsync(cancellationToken);
            return await MapOrderWithRefundsAsync(order, cancellationToken);
        }

        if (string.Equals(order.PayPalAuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            order.RecordVoid();
            await _db.SaveChangesAsync(cancellationToken);
            return await MapOrderWithRefundsAsync(order, cancellationToken);
        }

        try
        {
            await _payPal.VoidAuthorizationAsync(
                order.PayPalAuthorizationId!,
                $"eshop-order-{order.Id}-void-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsAlreadyReleasedAuthorizationError(ex))
        {
            _logger.LogInformation(
                "PayPal authorization {AuthorizationId} for order {OrderId} was already released; marking order cancelled.",
                order.PayPalAuthorizationId,
                order.Id);
        }

        order.RecordVoid();
        await _db.SaveChangesAsync(cancellationToken);
        return await MapOrderWithRefundsAsync(order, cancellationToken);
    }

    public async Task<RefundResultDto> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        buyerId = RequireBuyerId(buyerId);

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentException(400, "An idempotency key is required for refunds.");
        }

        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 255)
        {
            throw new PaymentException(400, "The idempotency key must be 255 characters or fewer.");
        }

        using var orderLock = await _locks.AcquireAsync($"order-{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentException(404, "Order not found.");
        }

        var refunds = await _db.OrderRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        var existing = refunds.FirstOrDefault(
            r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (amount.HasValue
                && Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero) != Math.Round(existing.Amount, 2, MidpointRounding.AwayFromZero))
            {
                throw new PaymentException(
                    409,
                    "This idempotency key was already used for a different refund amount.");
            }

            return MapRefundResult(order, existing);
        }

        var capturedAmount = order.CapturedAmount ?? 0m;
        if (order.PaymentStatus is not (OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
            || string.IsNullOrWhiteSpace(order.PayPalCaptureId)
            || capturedAmount <= 0m)
        {
            throw new PaymentException(409, "Order has no captured payment to refund.");
        }

        var remaining = Math.Round(capturedAmount - order.RefundedAmount, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0m)
        {
            throw new PaymentException(409, "Order has already been fully refunded.");
        }

        var refundAmount = amount.HasValue
            ? Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero)
            : remaining;

        if (refundAmount <= 0m)
        {
            throw new PaymentException(400, "Refund amount must be positive.");
        }

        if (refundAmount > remaining)
        {
            throw new PaymentException(
                409,
                $"Refund amount {refundAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount of {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.");
        }

        var currency = order.Currency ?? GetCurrency();
        var requestId = BuildRefundRequestId(order.Id, idempotencyKey);
        var paymentReference = string.IsNullOrWhiteSpace(order.PaymentReference)
            ? $"eshop-order-{order.Id}"
            : order.PaymentReference;

        var payPalRefund = await _payPal.RefundCaptureAsync(
            order.PayPalCaptureId!,
            refundAmount,
            currency,
            $"{paymentReference}-refund",
            reason,
            requestId,
            cancellationToken);

        if (!string.Equals(payPalRefund.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(payPalRefund.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentException(
                502,
                $"PayPal refund finished with status {payPalRefund.Status}.");
        }

        var refund = new OrderRefund(
            order.Id,
            idempotencyKey,
            payPalRefund.RefundId,
            payPalRefund.Status,
            payPalRefund.Amount,
            payPalRefund.Currency,
            reason,
            payPalRefund.CreateTime ?? DateTimeOffset.UtcNow);

        _db.OrderRefunds.Add(refund);
        order.RecordRefund(payPalRefund.Amount);
        await _db.SaveChangesAsync(cancellationToken);

        return MapRefundResult(order, refund);
    }

    public async Task<IReadOnlyList<OrderDto>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        buyerId = RequireBuyerId(buyerId);

        var orders = await _db.Orders
            .AsNoTracking()
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToArray();
        var refunds = orderIds.Length == 0
            ? new List<OrderRefund>()
            : await _db.OrderRefunds
                .AsNoTracking()
                .Where(r => orderIds.Contains(r.OrderId))
                .OrderBy(r => r.CreatedAt)
                .ToListAsync(cancellationToken);

        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());
        var defaultCurrency = _options.Currency;

        return orders
            .Select(order => MapOrder(
                order,
                refundsByOrder.TryGetValue(order.Id, out var orderRefunds) ? orderRefunds : new List<OrderRefund>(),
                defaultCurrency))
            .ToList();
    }

    public async Task<SavedCardDto> SaveCardAsync(
        string buyerId,
        PayPalCardDetails card,
        string? alias,
        CancellationToken cancellationToken = default)
    {
        buyerId = RequireBuyerId(buyerId);
        var normalized = NormalizeCard(card);

        if (alias is not null && alias.Trim().Length > 100)
        {
            throw new PaymentException(400, "Alias must be 100 characters or fewer.");
        }

        var requestId = $"eshop-vault-{Guid.NewGuid():N}";
        var token = await _payPal.CreatePaymentTokenAsync(normalized, requestId, cancellationToken);

        var last4 = !string.IsNullOrWhiteSpace(token.Last4)
            ? token.Last4
            : normalized.Number[^4..];

        var paymentMethod = new PaymentMethod(
            buyerId,
            token.TokenId,
            last4,
            token.Brand,
            token.Expiry ?? normalized.Expiry,
            token.CardholderName ?? normalized.Name,
            string.IsNullOrWhiteSpace(alias) ? null : alias.Trim());

        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        return MapSavedCard(paymentMethod);
    }

    public async Task<IReadOnlyList<SavedCardDto>> GetPaymentMethodsAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        buyerId = RequireBuyerId(buyerId);

        var methods = await _db.PaymentMethods
            .AsNoTracking()
            .Where(p => p.OwnerId == buyerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        return methods.Select(MapSavedCard).ToList();
    }

    public async Task DeletePaymentMethodAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        buyerId = RequireBuyerId(buyerId);

        using var cardLock = await _locks.AcquireAsync($"card-{paymentMethodId}", cancellationToken);

        var method = await _db.PaymentMethods.FirstOrDefaultAsync(
            p => p.Id == paymentMethodId && p.OwnerId == buyerId,
            cancellationToken);

        if (method is null)
        {
            throw new PaymentException(404, "Payment method not found.");
        }

        if (!string.IsNullOrWhiteSpace(method.CardId))
        {
            try
            {
                await _payPal.DeletePaymentTokenAsync(method.CardId!, cancellationToken);
            }
            catch (PayPalApiException ex) when (IsAlreadyDeletedTokenError(ex))
            {
                _logger.LogInformation(
                    "PayPal payment token {TokenId} for payment method {PaymentMethodId} was already removed.",
                    method.CardId,
                    method.Id);
            }
        }

        _db.PaymentMethods.Remove(method);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationReportDto> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to < from)
        {
            throw new PaymentException(400, "The 'to' date must be on or after the 'from' date.");
        }

        var transactions = await SearchAllTransactionsAsync(from, to, cancellationToken);

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);

        var refunds = await _db.OrderRefunds
            .AsNoTracking()
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var payPalIdToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var paymentReferenceToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            AddIdMapping(payPalIdToOrder, order.PayPalOrderId, order.Id);
            AddIdMapping(payPalIdToOrder, order.PayPalAuthorizationId, order.Id);
            AddIdMapping(payPalIdToOrder, order.PayPalCaptureId, order.Id);
            AddIdMapping(paymentReferenceToOrder, order.PaymentReference, order.Id);
        }

        foreach (var refund in refunds)
        {
            AddIdMapping(payPalIdToOrder, refund.PayPalRefundId, refund.OrderId);
        }

        var transactionDtos = new List<ReconciliationTransactionDto>();
        var matchedTransactionsByOrder = new Dictionary<int, List<string>>();

        foreach (var tx in transactions)
        {
            int? matchedOrderId = MatchOrderFromReference(tx.InvoiceId, paymentReferenceToOrder)
                ?? MatchOrderFromReference(tx.CustomField, paymentReferenceToOrder)
                ?? MatchOrderFromReference(tx.Subject, paymentReferenceToOrder);

            if (!matchedOrderId.HasValue)
            {
                matchedOrderId = MatchOrderFromMarker(tx.InvoiceId, ordersById)
                    ?? MatchOrderFromMarker(tx.CustomField, ordersById)
                    ?? MatchOrderFromMarker(tx.Subject, ordersById);
            }

            if (!matchedOrderId.HasValue)
            {
                matchedOrderId = MatchOrderFromPayPalId(payPalIdToOrder, tx.TransactionId)
                    ?? MatchOrderFromPayPalId(payPalIdToOrder, tx.ReferenceId);
            }

            var dto = new ReconciliationTransactionDto
            {
                TransactionId = tx.TransactionId,
                ReferenceId = tx.ReferenceId,
                ReferenceIdType = tx.ReferenceIdType,
                EventCode = tx.EventCode,
                Status = tx.Status,
                Amount = tx.Amount,
                Currency = tx.Currency,
                FeeAmount = tx.FeeAmount,
                InitiationDate = tx.InitiationDate,
                InvoiceId = tx.InvoiceId,
                CustomField = tx.CustomField,
                InstrumentType = tx.InstrumentType,
                MatchedOrderId = matchedOrderId,
                MatchStatus = matchedOrderId.HasValue ? "Matched" : "UnmatchedPayPal"
            };

            transactionDtos.Add(dto);

            if (matchedOrderId.HasValue)
            {
                if (!matchedTransactionsByOrder.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedTransactionsByOrder[matchedOrderId.Value] = list;
                }

                var transactionKey = string.IsNullOrWhiteSpace(tx.TransactionId)
                    ? tx.EventCode ?? string.Empty
                    : tx.TransactionId!;
                if (!list.Contains(transactionKey, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(transactionKey);
                }
            }
        }

        var eshopOrderDtos = new List<ReconciliationOrderDto>();
        var unmatchedEshopOrderDtos = new List<ReconciliationOrderDto>();
        var defaultCurrency = _options.Currency;

        foreach (var order in orders)
        {
            var orderRefunds = refundsByOrder.TryGetValue(order.Id, out var list)
                ? list
                : new List<OrderRefund>();

            var matched = matchedTransactionsByOrder.TryGetValue(order.Id, out var matchedIds)
                && matchedIds.Count > 0;

            var inRange = IsInRange(order.OrderDate, from, to)
                || IsInRange(order.PaymentUpdatedAt, from, to)
                || IsInRange(order.PaidAt, from, to)
                || IsInRange(order.FulfilledAt, from, to)
                || IsInRange(order.CancelledAt, from, to);

            if (!inRange && !matched)
            {
                continue;
            }

            var orderDto = new ReconciliationOrderDto
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                BuyerId = order.BuyerId,
                Total = order.Total(),
                Currency = order.Currency ?? defaultCurrency,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.PayPalAuthorizationId,
                CaptureId = order.PayPalCaptureId,
                RefundIds = orderRefunds.Select(r => r.PayPalRefundId).Where(id => !string.IsNullOrWhiteSpace(id)).ToList(),
                CapturedAmount = order.CapturedAmount,
                RefundedAmount = order.RefundedAmount,
                MatchedPayPalTransactionIds = matchedIds ?? new List<string>(),
                MatchStatus = matched ? "Matched" : "UnmatchedEshop"
            };

            eshopOrderDtos.Add(orderDto);

            var hasPaymentState = order.PaymentStatus is OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded;

            if (!matched && hasPaymentState)
            {
                unmatchedEshopOrderDtos.Add(orderDto);
            }
        }

        var unmatchedPayPalDtos = transactionDtos
            .Where(t => !t.MatchedOrderId.HasValue)
            .ToList();

        return new ReconciliationReportDto
        {
            From = from,
            To = to,
            GeneratedAt = DateTimeOffset.UtcNow,
            PayPalTransactions = transactionDtos,
            UnmatchedPayPalTransactions = unmatchedPayPalDtos,
            EshopOrders = eshopOrderDtos.OrderBy(o => o.OrderId).ToList(),
            UnmatchedEshopOrders = unmatchedEshopOrderDtos.OrderBy(o => o.OrderId).ToList(),
            Summary = new ReconciliationSummaryDto
            {
                TotalPayPalTransactions = transactionDtos.Count,
                MatchedPayPalTransactions = transactionDtos.Count(t => t.MatchedOrderId.HasValue),
                UnmatchedPayPalTransactions = unmatchedPayPalDtos.Count,
                TotalEshopOrders = eshopOrderDtos.Count,
                MatchedEshopOrders = eshopOrderDtos.Count(o => o.MatchStatus == "Matched"),
                UnmatchedEshopOrders = unmatchedEshopOrderDtos.Count
            }
        };
    }

    private async Task<List<PayPalTransactionInfo>> SearchAllTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        const int maxPagesPerWindow = 10000;

        var allTransactions = new List<PayPalTransactionInfo>();

        var windowStart = from;
        while (windowStart <= to)
        {
            var windowEnd = windowStart.AddDays(30);
            if (windowEnd > to)
            {
                windowEnd = to;
            }

            var page = 1;
            while (page <= maxPagesPerWindow)
            {
                var result = await _payPal.SearchTransactionsAsync(
                    windowStart,
                    windowEnd,
                    page,
                    pageSize,
                    cancellationToken);

                if (result.Transactions.Count == 0)
                {
                    break;
                }

                foreach (var tx in result.Transactions)
                {
                    allTransactions.Add(tx);
                }

                bool isLastPage;
                if (result.TotalPages > 0)
                {
                    isLastPage = page >= result.TotalPages;
                }
                else if (result.TotalItems > 0)
                {
                    isLastPage = page * pageSize >= result.TotalItems;
                }
                else
                {
                    isLastPage = result.Transactions.Count < pageSize;
                }

                if (isLastPage)
                {
                    break;
                }

                page++;
            }

            if (windowEnd >= to)
            {
                break;
            }

            windowStart = windowEnd.AddSeconds(1);
        }

        return allTransactions;
    }

    private async Task RenewAuthorizationAsync(
        Order order,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var reauthorized = await _payPal.ReauthorizeAsync(
                order.PayPalAuthorizationId!,
                amount,
                currency,
                $"eshop-order-{order.Id}-reauth-{Guid.NewGuid():N}",
                cancellationToken);

            order.RecordAuthorizationRenewed(
                reauthorized.AuthorizationId,
                reauthorized.Status,
                reauthorized.CreateTime,
                reauthorized.ExpirationTime);

            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.HasIssue("REAUTHORIZATION_TOO_SOON"))
        {
            // The authorization is still within its honor period; capture can proceed as-is.
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentException(
                409,
                "PayPal authorization has gone stale and can no longer be renewed, so the order cannot be fulfilled. "
                + "The shopper must authorize a new payment before fulfilment. "
                + $"PayPal reported: {ex.ErrorMessage}"
                + (ex.Issues.Count > 0 ? $" [{string.Join(", ", ex.Issues)}]" : string.Empty));
        }
    }

    private static bool IsStaleAuthorizationError(PayPalApiException ex)
    {
        if (ex.HasIssue("REAUTHORIZATION_TOO_SOON"))
        {
            return false;
        }

        foreach (var issue in ex.Issues)
        {
            if (issue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
                || issue.Contains("VOIDED", StringComparison.OrdinalIgnoreCase)
                || issue.Contains("DENIED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return ex.ErrorMessage.Contains("expired", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorMessage.Contains("voided", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyReleasedAuthorizationError(PayPalApiException ex)
    {
        if (ex.PayPalStatusCode == 404)
        {
            return true;
        }

        foreach (var issue in ex.Issues)
        {
            if (issue.Contains("VOIDED", StringComparison.OrdinalIgnoreCase)
                || issue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return ex.ErrorMessage.Contains("voided", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorMessage.Contains("expired", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyDeletedTokenError(PayPalApiException ex)
    {
        if (ex.PayPalStatusCode == 404)
        {
            return true;
        }

        foreach (var issue in ex.Issues)
        {
            if (issue.Contains("INVALID_RESOURCE_ID", StringComparison.OrdinalIgnoreCase)
                || issue.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase)
                || issue.Contains("DELETED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return ex.ErrorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorMessage.Contains("deleted", StringComparison.OrdinalIgnoreCase);
    }

    private Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<OrderDto> MapOrderWithRefundsAsync(Order order, CancellationToken cancellationToken)
    {
        var refunds = await _db.OrderRefunds
            .AsNoTracking()
            .Where(r => r.OrderId == order.Id)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        return MapOrder(order, refunds, _options.Currency);
    }

    private static OrderDto MapOrder(Order order, IEnumerable<OrderRefund> refunds, string defaultCurrency)
    {
        var currency = order.Currency ?? defaultCurrency;
        var refundList = refunds
            .OrderBy(r => r.CreatedAt)
            .Select(MapRefundDto)
            .ToList();
        var captured = order.CapturedAmount;
        var remaining = captured.HasValue
            ? Math.Max(0m, Math.Round(captured.Value - order.RefundedAmount, 2, MidpointRounding.AwayFromZero))
            : 0m;

        var payment = new PaymentDetailsDto
        {
            Provider = "PayPal",
            Status = order.PaymentStatus.ToString(),
            Currency = currency,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.PayPalAuthorizationStatus,
            AuthorizationCreateTime = order.PayPalAuthorizationCreateTime,
            AuthorizationExpirationTime = order.PayPalAuthorizationExpirationTime,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.PayPalCaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundable = remaining,
            Refunds = refundList
        };

        return new OrderDto
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = currency,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.PayPalAuthorizationStatus,
            AuthorizationCreateTime = order.PayPalAuthorizationCreateTime,
            AuthorizationExpirationTime = order.PayPalAuthorizationExpirationTime,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.PayPalCaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundable = remaining,
            PaidAt = order.PaidAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Payment = payment,
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units
            }).ToList(),
            Refunds = refundList
        };
    }

    private static OrderRefundDto MapRefundDto(OrderRefund refund)
    {
        return new OrderRefundDto
        {
            OrderRefundId = refund.Id,
            RefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Note = refund.Note,
            CreatedAt = refund.CreatedAt
        };
    }

    private static RefundResultDto MapRefundResult(Order order, OrderRefund refund)
    {
        var captured = order.CapturedAmount ?? 0m;
        var remaining = Math.Max(0m, Math.Round(captured - order.RefundedAmount, 2, MidpointRounding.AwayFromZero));
        return new RefundResultDto
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            IdempotencyKey = refund.IdempotencyKey,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            TotalRefunded = order.RefundedAmount,
            RemainingRefundable = remaining,
            Note = refund.Note,
            CreatedAt = refund.CreatedAt
        };
    }

    private static SavedCardDto MapSavedCard(PaymentMethod method)
    {
        return new SavedCardDto
        {
            PaymentMethodId = method.Id,
            Alias = method.Alias,
            Last4 = method.Last4,
            Brand = method.Brand,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    private static Address BuildAddress(ShippingAddressInput? input)
    {
        if (input is null)
        {
            return new Address("N/A", "N/A", "N/A", DefaultShippingCountry, "00000");
        }

        return new Address(
            string.IsNullOrWhiteSpace(input.Street) ? "N/A" : input.Street.Trim(),
            string.IsNullOrWhiteSpace(input.City) ? "N/A" : input.City.Trim(),
            string.IsNullOrWhiteSpace(input.State) ? "N/A" : input.State.Trim(),
            string.IsNullOrWhiteSpace(input.Country) ? DefaultShippingCountry : input.Country.Trim(),
            string.IsNullOrWhiteSpace(input.ZipCode) ? "00000" : input.ZipCode.Trim());
    }

    private static PayPalCardDetails NormalizeCard(PayPalCardDetails card)
    {
        if (card is null)
        {
            throw new PaymentException(400, "Card details are required.");
        }

        var name = (card.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentException(400, "Cardholder name is required.");
        }

        if (name.Length > 300)
        {
            throw new PaymentException(400, "Cardholder name must be 300 characters or fewer.");
        }

        var digits = new StringBuilder();
        foreach (var ch in card.Number ?? string.Empty)
        {
            if (char.IsDigit(ch))
            {
                digits.Append(ch);
            }
            else if (!char.IsWhiteSpace(ch) && ch != '-' && ch != '_')
            {
                throw new PaymentException(400, "Card number is invalid.");
            }
        }

        var number = digits.ToString();
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentException(400, "Card number is invalid.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (expiry is null)
        {
            throw new PaymentException(400, "Card expiry must be in YYYY-MM format.");
        }

        var cvvDigits = new StringBuilder();
        foreach (var ch in card.SecurityCode ?? string.Empty)
        {
            if (char.IsDigit(ch))
            {
                cvvDigits.Append(ch);
            }
        }

        var securityCode = cvvDigits.ToString();
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentException(400, "Card security code is invalid.");
        }

        var billing = card.BillingAddress;
        var line1 = string.IsNullOrWhiteSpace(billing?.AddressLine1) ? "N/A" : billing!.AddressLine1!.Trim();
        var line2 = string.IsNullOrWhiteSpace(billing?.AddressLine2) ? null : billing!.AddressLine2!.Trim();
        var city = string.IsNullOrWhiteSpace(billing?.City) ? "N/A" : billing!.City!.Trim();
        var state = string.IsNullOrWhiteSpace(billing?.State) ? "NA" : billing!.State!.Trim();
        var postal = string.IsNullOrWhiteSpace(billing?.PostalCode) ? "00000" : billing!.PostalCode!.Trim();
        var country = string.IsNullOrWhiteSpace(billing?.CountryCode)
            ? DefaultBillingCountry
            : billing!.CountryCode!.Trim().ToUpperInvariant();

        if (country.Length != 2)
        {
            throw new PaymentException(400, "Billing country code must be a two-character ISO code.");
        }

        if (line1.Length > 300 || (line2?.Length ?? 0) > 300 || city.Length > 120 || state.Length > 300 || postal.Length > 60)
        {
            throw new PaymentException(400, "Billing address field is too long.");
        }

        return new PayPalCardDetails(
            name,
            number,
            expiry,
            securityCode,
            new PayPalBillingAddress(line1, line2, city, state, postal, country));
    }

    private static string? NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            return null;
        }

        var value = expiry.Trim();
        if (Regex.IsMatch(value, @"^\d{4}-(0[1-9]|1[0-2])$"))
        {
            return value;
        }

        var monthYear = Regex.Match(value, @"^(0[1-9]|1[0-2])/(\d{4})$");
        if (monthYear.Success)
        {
            return $"{monthYear.Groups[2].Value}-{monthYear.Groups[1].Value}";
        }

        var monthYearShort = Regex.Match(value, @"^(0[1-9]|1[0-2])/(\d{2})$");
        if (monthYearShort.Success)
        {
            return $"20{monthYearShort.Groups[2].Value}-{monthYearShort.Groups[1].Value}";
        }

        var compact = Regex.Match(value, @"^(\d{4})(0[1-9]|1[0-2])$");
        if (compact.Success)
        {
            return $"{compact.Groups[1].Value}-{compact.Groups[2].Value}";
        }

        return null;
    }

    private string GetCurrency()
    {
        if (string.IsNullOrWhiteSpace(_options.Currency))
        {
            throw new PaymentException(500, "PayPal:Currency is not configured.");
        }

        return _options.Currency.Trim();
    }

    private static string RequireBuyerId(string? buyerId)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "Authenticated shopper identity is required.");
        }

        return buyerId;
    }

    private static string BuildRefundRequestId(int orderId, string idempotencyKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
        return $"eshop-order-{orderId}-refund-{hash[..32]}";
    }

    private static void AddIdMapping(Dictionary<string, int> map, string? id, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            map[id!] = orderId;
        }
    }

    private static int? MatchOrderFromReference(string? value, Dictionary<string, int> referencesToOrders)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return referencesToOrders.TryGetValue(value.Trim(), out var orderId) ? orderId : null;
    }

    private static int? MatchOrderFromMarker(string? value, IReadOnlyDictionary<int, Order> ordersById)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var marker = value.Trim();
        const string prefix = "eshop-order-";
        if (marker.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            marker = marker[prefix.Length..];
        }

        if (int.TryParse(marker, NumberStyles.Integer, CultureInfo.InvariantCulture, out var orderId)
            && ordersById.TryGetValue(orderId, out var order)
            && (!string.IsNullOrWhiteSpace(order.PayPalOrderId)
                || !string.IsNullOrWhiteSpace(order.PayPalAuthorizationId)
                || !string.IsNullOrWhiteSpace(order.PayPalCaptureId)))
        {
            return orderId;
        }

        return null;
    }

    private static int? MatchOrderFromPayPalId(Dictionary<string, int> map, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return map.TryGetValue(id!, out var orderId) ? orderId : null;
    }

    private static bool IsInRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value >= from && value.Value <= to;
    }
}
