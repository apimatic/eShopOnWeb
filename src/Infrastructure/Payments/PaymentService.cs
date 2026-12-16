using System;
using System.Collections.Concurrent;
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
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalSettings _settings;

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptions<PayPalSettings> settings)
    {
        _context = context;
        _payPalClient = payPalClient;
        _settings = settings.Value;
    }

    public async Task<OrderResult> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderLineInput> items,
        AddressInput? shippingAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        if (items is null || items.Count == 0)
        {
            throw new ValidationException("At least one catalog item is required.");
        }

        foreach (var line in items)
        {
            if (line.CatalogItemId <= 0)
            {
                throw new ValidationException("Each item must have a valid catalogItemId.");
            }

            if (line.Quantity <= 0)
            {
                throw new ValidationException("Each item quantity must be greater than zero.");
            }
        }

        var catalogIds = items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _context.CatalogItems
            .Where(i => catalogIds.Contains(i.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var byId = catalogItems.ToDictionary(i => i.Id);

        var missing = catalogIds.Where(id => !byId.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            throw new ValidationException($"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in items)
        {
            var catalogItem = byId[line.CatalogItemId];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, line.Quantity));
        }

        var address = BuildAddress(shippingAddress);
        var order = new Order(buyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return MapOrder(order, null, GetCurrency());
    }

    public async Task<OrderResult> PayOrderAsync(
        string buyerId,
        int orderId,
        int? paymentMethodId,
        PayPalCardDetails? card,
        CancellationToken cancellationToken)
    {
        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken).ConfigureAwait(false);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken).ConfigureAwait(false);

            if (order.Status == OrderStatus.Cancelled)
            {
                throw new ConflictException($"Order {orderId} is cancelled and cannot be paid.");
            }

            if (payment is not null && !string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                if (payment.VoidStatus == "VOIDED" || string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ConflictException($"Order {orderId} has a voided authorization and cannot be paid again.");
                }

                return MapOrder(order, payment, payment.Currency);
            }

            if (order.Status != OrderStatus.AwaitingPayment)
            {
                throw new ConflictException($"Order {orderId} is in status {order.Status} and is not awaiting payment.");
            }

            if (paymentMethodId.HasValue && card is not null)
            {
                throw new ValidationException("Provide either card details or a saved payment method, not both.");
            }

            if (!paymentMethodId.HasValue && card is null)
            {
                throw new ValidationException("Card details or a saved payment method are required to pay for the order.");
            }

            var currency = GetCurrency();
            var amount = RoundMoney(order.Total());
            if (amount <= 0)
            {
                throw new ValidationException("Order total must be greater than zero.");
            }

            var paymentReference = string.IsNullOrWhiteSpace(order.PaymentReference)
                ? Guid.NewGuid().ToString("N")
                : order.PaymentReference;
            var customId = $"ESW-{orderId}-{paymentReference}";
            var invoiceId = customId;
            var requestId = $"esw-pay-{paymentReference}";

            PayPalAuthorizationResult authorization;
            string paymentMethodReference;

            if (paymentMethodId.HasValue)
            {
                var saved = await _context.PaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == paymentMethodId.Value && m.OwnerId == buyerId, cancellationToken)
                    .ConfigureAwait(false);
                if (saved is null || string.IsNullOrWhiteSpace(saved.CardId))
                {
                    throw new NotFoundException("Saved payment method was not found.");
                }

                paymentMethodReference = $"saved-card:{saved.Id}";
                authorization = await _payPalClient.AuthorizeWithVaultAsync(
                    saved.CardId,
                    amount,
                    currency,
                    customId,
                    invoiceId,
                    requestId,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var normalizedCard = NormalizeCard(card!, new AddressInput
                {
                    Street = order.ShipToAddress.Street,
                    City = order.ShipToAddress.City,
                    State = order.ShipToAddress.State,
                    Country = order.ShipToAddress.Country,
                    ZipCode = order.ShipToAddress.ZipCode
                });
                paymentMethodReference = "one-off-card";
                authorization = await _payPalClient.AuthorizeWithCardAsync(
                    normalizedCard,
                    amount,
                    currency,
                    customId,
                    invoiceId,
                    requestId,
                    cancellationToken).ConfigureAwait(false);
            }

            if (authorization.PayerActionRequired
                || string.Equals(authorization.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentApprovalRequiredException(
                    "PayPal requires shopper approval in a browser for this card payment. This integration does not implement an approval round-trip.");
            }

            if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
            {
                throw new PaymentProviderException(
                    $"PayPal did not return an authorization for order {orderId} (status: {authorization.Status}).",
                    502);
            }

            if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentProviderException("PayPal denied the card authorization.", 422);
            }

            if (RoundMoney(authorization.Amount) != amount
                || (!string.IsNullOrWhiteSpace(authorization.Currency)
                    && !string.Equals(authorization.Currency, currency, StringComparison.OrdinalIgnoreCase)))
            {
                throw new PaymentProviderException(
                    $"PayPal authorized {authorization.Amount:0.00} {authorization.Currency}, which does not match the order total {amount:0.00} {currency}.",
                    502);
            }

            payment = new OrderPayment(
                orderId,
                currency,
                amount,
                authorization.PayPalOrderId,
                authorization.AuthorizationId,
                authorization.Status,
                authorization.ExpirationTime,
                authorization.CreateTime ?? DateTimeOffset.UtcNow,
                paymentMethodReference,
                invoiceId,
                customId);
            _context.OrderPayments.Add(payment);
            order.MarkAuthorized();
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return MapOrder(order, payment, currency);
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<OrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken).ConfigureAwait(false);
            if (order is null)
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken).ConfigureAwait(false);
            if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new ConflictException($"Order {orderId} has not been paid/authorized; pay for the order before fulfilling it.");
            }

            if (!string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                return MapOrder(order, payment, payment.Currency);
            }

            if (order.Status == OrderStatus.Cancelled)
            {
                throw new ConflictException($"Order {orderId} is cancelled and cannot be fulfilled.");
            }

            if (order.Status != OrderStatus.Authorized)
            {
                throw new ConflictException($"Order {orderId} is in status {order.Status} and cannot be fulfilled.");
            }

            var amount = payment.AuthorizedAmount;
            var currency = payment.Currency;
            var now = DateTimeOffset.UtcNow;
            var authorizationId = payment.AuthorizationId;
            PayPalCaptureResult capture;

            if (payment.IsAuthorizationExpired(now) || payment.IsBeyondHonorPeriod(now))
            {
                authorizationId = await ReauthorizeOrThrowAsync(
                    payment,
                    orderId,
                    amount,
                    currency,
                    cancellationToken).ConfigureAwait(false);
                capture = await CaptureOrThrowAsync(
                    authorizationId,
                    amount,
                    currency,
                    payment.InvoiceId,
                    $"esw-capture-{authorizationId}-reauth",
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    capture = await CaptureOrThrowAsync(
                        authorizationId,
                        amount,
                        currency,
                        payment.InvoiceId,
                        $"esw-capture-{authorizationId}",
                        cancellationToken).ConfigureAwait(false);
                }
                catch (PaymentProviderException ex) when (IsAuthorizationExpiredError(ex))
                {
                    authorizationId = await ReauthorizeOrThrowAsync(
                        payment,
                        orderId,
                        amount,
                        currency,
                        cancellationToken).ConfigureAwait(false);
                    capture = await CaptureOrThrowAsync(
                        authorizationId,
                        amount,
                        currency,
                        payment.InvoiceId,
                        $"esw-capture-{authorizationId}-reauth",
                        cancellationToken).ConfigureAwait(false);
                }
            }

            if (string.IsNullOrWhiteSpace(capture.CaptureId))
            {
                throw new PaymentProviderException("PayPal did not return a capture id.", 502);
            }

            if (string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentProviderException($"PayPal capture {capture.CaptureId} ended with status {capture.Status}.", 422);
            }

            payment.MarkCaptured(
                capture.CaptureId,
                capture.Status,
                capture.CapturedAmount,
                capture.PayPalFee,
                capture.NetAmount,
                DateTimeOffset.UtcNow);
            order.MarkFulfilled();
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return MapOrder(order, payment, currency);
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<OrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken).ConfigureAwait(false);
            if (order is null)
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken).ConfigureAwait(false);

            if (order.Status == OrderStatus.Cancelled)
            {
                return MapOrder(order, payment, payment?.Currency ?? GetCurrency());
            }

            if (!string.IsNullOrWhiteSpace(payment?.CaptureId)
                || order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                throw new ConflictException($"Order {orderId} has already been fulfilled/captured; use the refunds endpoint instead of cancel.");
            }

            if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                order.MarkCancelled();
                await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return MapOrder(order, payment, payment?.Currency ?? GetCurrency());
            }

            if (payment.VoidStatus == "VOIDED"
                || string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                order.MarkCancelled();
                await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return MapOrder(order, payment, payment.Currency);
            }

            try
            {
                await _payPalClient.VoidAuthorizationAsync(
                    payment.AuthorizationId,
                    $"esw-void-{payment.AuthorizationId}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PaymentProviderException ex) when (IsAlreadyVoidedError(ex))
            {
                // Idempotent outcome: the authorization is already voided at PayPal.
            }
            catch (PaymentProviderException ex) when (IsAlreadyCapturedError(ex))
            {
                throw new ConflictException(
                    $"Order {orderId} has already been captured at PayPal and cannot be cancelled; use the refunds endpoint instead.");
            }

            payment.MarkVoided("VOIDED");
            payment.UpdateAuthorization(
                null,
                payment.AuthorizationId,
                "VOIDED",
                payment.AuthorizationExpiresAt,
                payment.AuthorizationCreatedAt);
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return MapOrder(order, payment, payment.Currency);
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<RefundResult> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ValidationException("An idempotencyKey is required for refunds.");
        }

        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 200)
        {
            throw new ValidationException("idempotencyKey must be 200 characters or fewer.");
        }

        if (amount.HasValue)
        {
            if (amount.Value <= 0)
            {
                throw new ValidationException("Refund amount must be greater than zero.");
            }

            if (decimal.Round(amount.Value, 2) != amount.Value)
            {
                throw new ValidationException("Refund amount must have at most two decimal places.");
            }
        }

        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken).ConfigureAwait(false);
            if (order is null)
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken).ConfigureAwait(false);
            if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId) || payment.CapturedAmount <= 0)
            {
                throw new ConflictException($"Order {orderId} has not been fulfilled/captured; refunds are only possible after fulfilment.");
            }

            var existing = payment.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (amount.HasValue && decimal.Round(amount.Value, 2) != existing.Amount)
                {
                    throw new ConflictException(
                        $"Idempotency key '{idempotencyKey}' was already used for a refund of {existing.Amount:0.00}; it cannot be reused for a different amount.");
                }

                return new RefundResult
                {
                    OrderId = orderId,
                    RefundId = existing.PayPalRefundId,
                    Amount = existing.Amount,
                    Currency = existing.Currency,
                    Status = existing.Status,
                    TotalRefundedAmount = payment.RefundedAmount
                };
            }

            var remaining = RoundMoney(payment.CapturedAmount - payment.RefundedAmount);
            if (remaining <= 0)
            {
                throw new ConflictException($"Order {orderId} has already been fully refunded.");
            }

            var refundAmount = amount.HasValue ? RoundMoney(amount.Value) : remaining;
            if (refundAmount > remaining)
            {
                throw new ValidationException(
                    $"Refund amount {refundAmount:0.00} exceeds the remaining refundable amount {remaining:0.00} for order {orderId}.");
            }

            if (refundAmount <= 0)
            {
                throw new ValidationException("Refund amount must be greater than zero.");
            }

            decimal? payPalAmount = payment.RefundedAmount == 0 && refundAmount == payment.CapturedAmount
                ? null
                : refundAmount;
            var requestId = DeriveRefundRequestId(payment.CaptureId!, idempotencyKey);
            var refund = await _payPalClient.RefundCaptureAsync(
                payment.CaptureId!,
                payPalAmount,
                payment.Currency,
                payment.InvoiceId,
                payment.CustomId,
                note,
                requestId,
                cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(refund.RefundId))
            {
                throw new PaymentProviderException("PayPal did not return a refund id.", 502);
            }

            if (string.Equals(refund.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(refund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentProviderException($"PayPal refund {refund.RefundId} ended with status {refund.Status}.", 422);
            }

            var actualAmount = refund.Amount > 0 ? RoundMoney(refund.Amount) : refundAmount;
            var refundEntity = new PaymentRefund(
                payment.Id,
                orderId,
                refund.RefundId,
                actualAmount,
                string.IsNullOrWhiteSpace(refund.Currency) ? payment.Currency : refund.Currency,
                refund.Status,
                idempotencyKey,
                note);
            payment.AddRefund(refundEntity);
            payment.UpdateRefundState(payment.RefundedAmount >= payment.CapturedAmount ? "REFUNDED" : "PARTIALLY_REFUNDED");
            order.MarkRefundState(payment.RefundedAmount, payment.CapturedAmount);
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return new RefundResult
            {
                OrderId = orderId,
                RefundId = refund.RefundId,
                Amount = actualAmount,
                Currency = refundEntity.Currency,
                Status = refund.Status,
                TotalRefundedAmount = payment.RefundedAmount
            };
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<IReadOnlyList<OrderResult>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.OrderPayments
            .Include(p => p.Refunds)
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);
        var currency = string.IsNullOrWhiteSpace(_settings.Currency) ? string.Empty : _settings.Currency.Trim().ToUpperInvariant();

        return orders.Select(o =>
        {
            paymentsByOrder.TryGetValue(o.Id, out var payment);
            return MapOrder(o, payment, payment?.Currency ?? currency);
        }).ToList();
    }

    public async Task<ReconciliationResult> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (from >= to)
        {
            throw new ValidationException("'from' must be earlier than 'to'.");
        }

        var currency = GetCurrency();
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        var transactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var chunkStart = fromUtc;
        while (chunkStart < toUtc)
        {
            var chunkEnd = chunkStart.AddDays(30);
            if (chunkEnd > toUtc)
            {
                chunkEnd = toUtc;
            }

            var page = 1;
            while (page <= 1000)
            {
                var result = await _payPalClient.SearchTransactionsAsync(
                    chunkStart,
                    chunkEnd,
                    page,
                    500,
                    cancellationToken).ConfigureAwait(false);

                foreach (var transaction in result.Transactions)
                {
                    var key = string.Join("|",
                        transaction.TransactionId,
                        transaction.EventCode,
                        transaction.Status,
                        transaction.Amount.ToString(CultureInfo.InvariantCulture),
                        transaction.Currency,
                        transaction.InitiationDate?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                    if (seen.Add(key))
                    {
                        transactions.Add(transaction);
                    }
                }

                if (result.Transactions.Count == 0)
                {
                    break;
                }

                if (result.TotalPages.HasValue && page >= result.TotalPages.Value)
                {
                    break;
                }

                if (result.Transactions.Count < 500)
                {
                    break;
                }

                page++;
            }

            if (chunkEnd <= chunkStart)
            {
                break;
            }

            chunkStart = chunkEnd;
        }

        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.OrderDate >= fromUtc && o.OrderDate <= toUtc)
            .OrderBy(o => o.OrderDate)
            .ThenBy(o => o.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.OrderPayments
            .Include(p => p.Refunds)
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);

        var reconciliationOrders = new List<ReconciliationOrder>();
        var orderLookup = new List<(ReconciliationOrder Order, HashSet<string> Identifiers)>();
        foreach (var order in orders)
        {
            paymentsByOrder.TryGetValue(order.Id, out var payment);
            var reconciliationOrder = new ReconciliationOrder
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                Total = RoundMoney(order.Total()),
                Currency = payment?.Currency ?? currency,
                OrderDate = order.OrderDate,
                InvoiceId = payment?.InvoiceId,
                CustomId = payment?.CustomId,
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                AuthorizationStatus = payment?.AuthorizationStatus,
                CaptureId = payment?.CaptureId,
                CaptureStatus = payment?.CaptureStatus,
                CapturedAmount = payment?.CapturedAmount ?? 0,
                RefundedAmount = payment?.RefundedAmount ?? 0,
                RefundIds = payment?.Refunds.Select(r => r.PayPalRefundId).ToList() ?? new List<string>()
            };
            reconciliationOrders.Add(reconciliationOrder);

            var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (payment is not null)
            {
                AddIdentifier(identifiers, payment.InvoiceId);
                AddIdentifier(identifiers, payment.CustomId);
                AddIdentifier(identifiers, payment.PayPalOrderId);
                AddIdentifier(identifiers, payment.AuthorizationId);
                AddIdentifier(identifiers, payment.CaptureId);
                foreach (var refund in payment.Refunds)
                {
                    AddIdentifier(identifiers, refund.PayPalRefundId);
                }
            }

            orderLookup.Add((reconciliationOrder, identifiers));
        }

        var resultReport = new ReconciliationResult
        {
            From = fromUtc,
            To = toUtc,
            Currency = currency,
            Orders = reconciliationOrders
        };

        foreach (var transaction in transactions)
        {
            var mapped = new ReconciliationPayPalTransaction
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                ReferenceIdType = transaction.ReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                FeeAmount = transaction.FeeAmount,
                Currency = transaction.Currency,
                InitiationDate = transaction.InitiationDate,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                Subject = transaction.Subject
            };

            var matchedOrder = orderLookup.FirstOrDefault(entry => TransactionMatches(entry.Identifiers, transaction));
            if (matchedOrder.Order is not null)
            {
                mapped.MatchedOrderId = matchedOrder.Order.OrderId;
                matchedOrder.Order.MatchedPayPalTransactionIds.Add(transaction.TransactionId);
                resultReport.Matched.Add(new ReconciliationMatch
                {
                    OrderId = matchedOrder.Order.OrderId,
                    PayPalTransactionId = transaction.TransactionId,
                    EventCode = transaction.EventCode,
                    Amount = transaction.Amount,
                    Currency = transaction.Currency
                });
            }
            else
            {
                resultReport.UnmatchedPayPalTransactions.Add(mapped);
            }

            resultReport.PayPalTransactions.Add(mapped);
        }

        resultReport.UnmatchedOrders = reconciliationOrders
            .Where(o => o.CapturedAmount > 0)
            .Where(o => o.MatchedPayPalTransactionIds.Count == 0)
            .ToList();

        return resultReport;
    }

    public async Task<SavedCardResult> SaveCardAsync(
        string buyerId,
        PayPalCardDetails card,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        var normalizedCard = NormalizeCard(card, null);
        var customerId = BuildCustomerId(buyerId);
        var setupRequestId = "esw-setup-" + Guid.NewGuid().ToString("N");
        var setup = await _payPalClient.CreateSetupTokenAsync(
            normalizedCard,
            customerId,
            setupRequestId,
            cancellationToken).ConfigureAwait(false);

        if (setup.PayerActionRequired
            || string.Equals(setup.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentApprovalRequiredException(
                "PayPal requires shopper approval in a browser to save this card. This integration does not implement an approval round-trip.");
        }

        if (!string.Equals(setup.Status, "APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentProviderException(
                $"PayPal setup token {setup.SetupTokenId} has status '{setup.Status}' and cannot be vaulted without payer action.",
                422);
        }

        var tokenRequestId = "esw-token-" + Guid.NewGuid().ToString("N");
        var token = await _payPalClient.CreatePaymentTokenAsync(
            setup.SetupTokenId,
            customerId,
            tokenRequestId,
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token.TokenId))
        {
            throw new PaymentProviderException("PayPal did not return a vaulted payment token id.", 502);
        }

        var last4 = !string.IsNullOrWhiteSpace(token.Last4)
            ? token.Last4
            : (normalizedCard.Number.Length >= 4 ? normalizedCard.Number[^4..] : null);
        var brand = !string.IsNullOrWhiteSpace(token.Brand) ? token.Brand : setup.Brand;
        var expiry = !string.IsNullOrWhiteSpace(token.Expiry) ? token.Expiry : normalizedCard.Expiry;
        var cardholderName = !string.IsNullOrWhiteSpace(token.CardholderName)
            ? token.CardholderName
            : (!string.IsNullOrWhiteSpace(setup.CardholderName) ? setup.CardholderName : normalizedCard.Name);

        var method = new PaymentMethod(buyerId, token.TokenId, last4, brand, expiry, cardholderName);
        _context.PaymentMethods.Add(method);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return MapSavedCard(method);
    }

    public async Task<IReadOnlyList<SavedCardResult>> ListCardsAsync(
        string buyerId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        var methods = await _context.PaymentMethods
            .Where(m => m.OwnerId == buyerId)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return methods.Select(MapSavedCard).ToList();
    }

    public async Task DeleteCardAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        var method = await _context.PaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == buyerId, cancellationToken)
            .ConfigureAwait(false);
        if (method is null)
        {
            throw new NotFoundException("Saved payment method was not found.");
        }

        if (!string.IsNullOrWhiteSpace(method.CardId))
        {
            await _payPalClient.DeletePaymentTokenAsync(method.CardId, cancellationToken).ConfigureAwait(false);
        }

        _context.PaymentMethods.Remove(method);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ReauthorizeOrThrowAsync(
        OrderPayment payment,
        int orderId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var reauthorized = await _payPalClient.ReauthorizeAsync(
                payment.AuthorizationId,
                amount,
                currency,
                $"esw-reauth-{payment.AuthorizationId}",
                cancellationToken).ConfigureAwait(false);

            if (string.Equals(reauthorized.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new ConflictException(
                    $"PayPal denied reauthorization for order {orderId} (authorization {payment.AuthorizationId}). The operator must cancel the order or obtain a new payment authorization from the shopper before fulfilling.");
            }

            var newAuthorizationId = string.IsNullOrWhiteSpace(reauthorized.AuthorizationId)
                ? payment.AuthorizationId
                : reauthorized.AuthorizationId;
            payment.UpdateAuthorization(
                null,
                newAuthorizationId,
                reauthorized.Status,
                reauthorized.ExpirationTime,
                reauthorized.CreateTime ?? DateTimeOffset.UtcNow);
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return newAuthorizationId;
        }
        catch (PaymentProviderException ex)
        {
            throw new ConflictException(
                $"PayPal authorization {payment.AuthorizationId} for order {orderId} has gone stale and can no longer be renewed automatically ({ex.Message}). "
                + "It may be past PayPal's reauthorization window (authorizations can only be renewed within 29 days). "
                + "The operator must cancel the order or obtain a new payment authorization from the shopper before fulfilling.");
        }
    }

    private async Task<PayPalCaptureResult> CaptureOrThrowAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _payPalClient.CaptureAuthorizationAsync(
                authorizationId,
                amount,
                currency,
                invoiceId,
                requestId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PaymentProviderException ex) when (IsAuthorizationExpiredError(ex))
        {
            throw;
        }
        catch (PaymentProviderException ex) when (IsAlreadyCapturedError(ex))
        {
            throw new ConflictException(
                $"PayPal reports authorization {authorizationId} has already been captured. Refresh the order or contact support before retrying fulfilment. ({ex.Message})");
        }
    }

    private static bool IsAuthorizationExpiredError(PaymentProviderException ex)
    {
        var text = string.Join(" ", new[] { ex.ProviderError, ex.Message }.Concat(ex.Issues));
        return ContainsAny(text,
            "AUTHORIZATION_EXPIRED",
            "AUTH_EXPIRED",
            "EXPIRED",
            "HONOR",
            "INVALID_AUTHORIZATION",
            "REAUTHORIZATION");
    }

    private static bool IsAlreadyVoidedError(PaymentProviderException ex)
    {
        var text = string.Join(" ", new[] { ex.ProviderError, ex.Message }.Concat(ex.Issues));
        return ContainsAny(text, "ALREADY_VOIDED", "AUTHORIZATION_VOIDED", "VOIDED");
    }

    private static bool IsAlreadyCapturedError(PaymentProviderException ex)
    {
        var text = string.Join(" ", new[] { ex.ProviderError, ex.Message }.Concat(ex.Issues));
        return ContainsAny(text, "ALREADY_CAPTURED", "AUTHORIZATION_CAPTURED", "CAPTURED");
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        return terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static PayPalCardDetails NormalizeCard(PayPalCardDetails card, AddressInput? fallbackAddress)
    {
        if (card is null)
        {
            throw new ValidationException("Card details are required.");
        }

        if (string.IsNullOrWhiteSpace(card.Name))
        {
            throw new ValidationException("Cardholder name is required.");
        }

        var digits = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            throw new ValidationException("Card number must contain 13 to 19 digits.");
        }

        var securityCode = new string((card.SecurityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new ValidationException("Card security code must contain 3 or 4 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);

        var addressLine1 = FirstNonEmpty(card.AddressLine1, fallbackAddress?.Street, "1 Main St");
        var city = FirstNonEmpty(card.City, fallbackAddress?.City, "San Jose");
        var state = FirstNonEmpty(card.State, fallbackAddress?.State, "CA");
        var postalCode = FirstNonEmpty(card.PostalCode, fallbackAddress?.ZipCode, "95131");
        var countryCode = NormalizeCountryCode(FirstNonEmpty(card.CountryCode, fallbackAddress?.Country, "US"));

        return new PayPalCardDetails
        {
            Name = card.Name.Trim(),
            Number = digits,
            Expiry = expiry,
            SecurityCode = securityCode,
            AddressLine1 = addressLine1,
            AddressLine2 = card.AddressLine2,
            City = city,
            State = state,
            PostalCode = postalCode,
            CountryCode = countryCode
        };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new ValidationException("Card expiry is required in YYYY-MM format.");
        }

        var value = expiry.Trim();
        int year;
        int month;

        var yearFirstDash = Regex.Match(value, @"^(\d{4})[-/](\d{1,2})$");
        var yearFirstDate = Regex.Match(value, @"^(\d{4})[-/](\d{1,2})[-/]\d{1,2}$");
        var monthFirst = Regex.Match(value, @"^(\d{1,2})[-/](\d{4})$");
        var monthFirstShort = Regex.Match(value, @"^(\d{1,2})[-/](\d{2})$");

        if (yearFirstDash.Success)
        {
            year = int.Parse(yearFirstDash.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(yearFirstDash.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else if (yearFirstDate.Success)
        {
            year = int.Parse(yearFirstDate.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(yearFirstDate.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else if (monthFirst.Success)
        {
            month = int.Parse(monthFirst.Groups[1].Value, CultureInfo.InvariantCulture);
            year = int.Parse(monthFirst.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else if (monthFirstShort.Success)
        {
            month = int.Parse(monthFirstShort.Groups[1].Value, CultureInfo.InvariantCulture);
            year = 2000 + int.Parse(monthFirstShort.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            throw new ValidationException("Card expiry must be in YYYY-MM format.");
        }

        if (month < 1 || month > 12)
        {
            throw new ValidationException("Card expiry month is invalid.");
        }

        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw new ValidationException("Card has expired.");
        }

        return $"{year:D4}-{month:D2}";
    }

    private static string NormalizeCountryCode(string country)
    {
        var trimmed = country.Trim();
        if (trimmed.Length == 2)
        {
            return trimmed.ToUpperInvariant();
        }

        return trimmed.ToLowerInvariant() switch
        {
            "united states" or "usa" or "united states of america" => "US",
            "united kingdom" or "uk" or "great britain" => "GB",
            "canada" => "CA",
            "australia" => "AU",
            "germany" => "DE",
            "france" => "FR",
            _ => "US"
        };
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
    }

    private static Address BuildAddress(AddressInput? input)
    {
        return new Address(
            FirstNonEmpty(input?.Street, "1 Main St"),
            FirstNonEmpty(input?.City, "San Jose"),
            FirstNonEmpty(input?.State, "CA"),
            FirstNonEmpty(input?.Country, "US"),
            FirstNonEmpty(input?.ZipCode, "95131"));
    }

    private static string BuildCustomerId(string buyerId)
    {
        var trimmed = buyerId.Trim();
        var sanitized = new StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                sanitized.Append(c);
            }
            else if (sanitized.Length == 0 || sanitized[^1] != '-')
            {
                sanitized.Append('-');
            }
        }

        var result = sanitized.ToString().Trim('-');
        if (result.Length > 0 && result.Length <= 64)
        {
            return result;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return "esw-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static string DeriveRefundRequestId(string captureId, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{captureId}:{idempotencyKey}"));
        return "esw-refund-" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool TransactionMatches(HashSet<string> identifiers, PayPalTransaction transaction)
    {
        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId) && identifiers.Contains(transaction.InvoiceId))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(transaction.CustomField) && identifiers.Contains(transaction.CustomField))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) && identifiers.Contains(transaction.PayPalReferenceId))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(transaction.TransactionId) && identifiers.Contains(transaction.TransactionId))
        {
            return true;
        }

        return false;
    }

    private static void AddIdentifier(HashSet<string> identifiers, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            identifiers.Add(value);
        }
    }

    private static decimal RoundMoney(decimal value)
    {
        return decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    private string GetCurrency()
    {
        if (string.IsNullOrWhiteSpace(_settings.Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured (for example from PAYPAL_CURRENCY).");
        }

        return _settings.Currency.Trim().ToUpperInvariant();
    }

    private static SemaphoreSlim GetOrderLock(int orderId)
    {
        return OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
    }

    private static OrderResult MapOrder(Order order, OrderPayment? payment, string currency)
    {
        return new OrderResult
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Status = order.Status.ToString(),
            Total = RoundMoney(order.Total()),
            Currency = payment?.Currency ?? currency,
            Items = order.OrderItems.Select(item => new OrderItemResult
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                UnitPrice = item.UnitPrice,
                Quantity = item.Units
            }).ToList(),
            Payment = payment is null ? null : MapPayment(payment)
        };
    }

    private static PaymentStateResult MapPayment(OrderPayment payment)
    {
        return new PaymentStateResult
        {
            Currency = payment.Currency,
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAmount = payment.AuthorizedAmount,
            PaymentMethodReference = payment.PaymentMethodReference,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            RefundedAmount = payment.RefundedAmount,
            VoidStatus = payment.VoidStatus,
            VoidedAt = payment.VoidedAt,
            CapturedAt = payment.CapturedAt,
            Refunds = payment.Refunds
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .Select(r => new RefundStateResult
                {
                    RefundId = r.PayPalRefundId,
                    Amount = r.Amount,
                    Currency = r.Currency,
                    Status = r.Status,
                    IdempotencyKey = r.IdempotencyKey,
                    Note = r.Note,
                    CreatedAt = r.CreatedAt
                }).ToList()
        };
    }

    private static SavedCardResult MapSavedCard(PaymentMethod method)
    {
        return new SavedCardResult
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            Alias = method.Alias,
            CreatedAt = method.CreatedAt
        };
    }
}
