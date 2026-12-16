using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext context, IPayPalClient payPalClient, PayPalOptions options, ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _options = options;
        _logger = logger;
    }

    private static SemaphoreSlim LockFor(int orderId) => OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));

    public async Task<PaymentOperationResult<OrderSummary>> PlaceOrderAsync(PlaceOrderCommand command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command.BuyerId))
        {
            return PaymentOperationResult<OrderSummary>.Fail(401, "The caller identity could not be determined.");
        }

        if (command.Items is null || command.Items.Count == 0)
        {
            return PaymentOperationResult<OrderSummary>.Fail(400, "At least one order item is required.");
        }

        if (command.Items.Any(i => i.Quantity <= 0))
        {
            return PaymentOperationResult<OrderSummary>.Fail(400, "Every order item quantity must be greater than zero.");
        }

        var requestedItems = command.Items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new { CatalogItemId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .ToList();

        if (requestedItems.Any(i => i.CatalogItemId <= 0))
        {
            return PaymentOperationResult<OrderSummary>.Fail(400, "Every catalogItemId must be a positive integer.");
        }

        var ids = requestedItems.Select(i => i.CatalogItemId).ToList();
        var catalogItems = await _context.CatalogItems
            .Where(i => ids.Contains(i.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            return PaymentOperationResult<OrderSummary>.Fail(404, $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requested in requestedItems)
        {
            var catalogItem = catalogItems.First(c => c.Id == requested.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requested.Quantity));
        }

        var addressInput = command.ShippingAddress;
        var address = new Address(
            string.IsNullOrWhiteSpace(addressInput?.Street) ? "1 Main St" : addressInput!.Street!,
            string.IsNullOrWhiteSpace(addressInput?.City) ? "San Jose" : addressInput!.City!,
            string.IsNullOrWhiteSpace(addressInput?.State) ? "CA" : addressInput!.State!,
            string.IsNullOrWhiteSpace(addressInput?.Country) ? "US" : addressInput!.Country!,
            string.IsNullOrWhiteSpace(addressInput?.ZipCode) ? "95131" : addressInput!.ZipCode!);

        var order = new Order(command.BuyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        var payment = new Payment(order.Id, command.BuyerId, _options.ResolveCurrency(), order.Total());
        _context.Payments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        var summary = BuildOrderSummary(order, payment, new List<PaymentRefund>());
        return PaymentOperationResult<OrderSummary>.Ok(summary, 201);
    }

    public async Task<PaymentOperationResult<OrderSummary>> PayOrderAsync(PayOrderCommand command, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(command.OrderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(command.OrderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, command.BuyerId, StringComparison.Ordinal))
            {
                return PaymentOperationResult<OrderSummary>.Fail(404, "Order not found.");
            }

            var payment = await LoadPaymentAsync(order.Id, cancellationToken);
            if (payment is null)
            {
                payment = new Payment(order.Id, order.BuyerId, _options.ResolveCurrency(), order.Total());
                _context.Payments.Add(payment);
                await _context.SaveChangesAsync(cancellationToken);
            }

            if (order.FulfilmentStatus == FulfilmentStatuses.Cancelled || payment.Status == PaymentStatuses.Voided)
            {
                return PaymentOperationResult<OrderSummary>.Fail(409, "This order has been cancelled and cannot be paid.");
            }

            if (payment.Status is PaymentStatuses.Authorized or PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            {
                var existing = await BuildOrderSummaryWithRefundsAsync(order, payment, cancellationToken);
                return PaymentOperationResult<OrderSummary>.Ok(existing);
            }

            string? vaultId = null;
            CardInput? card = null;

            if (command.PaymentMethodId.HasValue)
            {
                var saved = await _context.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == command.PaymentMethodId.Value && m.BuyerId == command.BuyerId, cancellationToken);
                if (saved is null)
                {
                    return PaymentOperationResult<OrderSummary>.Fail(404, "Saved payment method not found.");
                }
                vaultId = saved.ProviderPaymentTokenId;
            }
            else if (command.Card is not null)
            {
                var validationError = ValidateCard(command.Card);
                if (validationError is not null)
                {
                    return PaymentOperationResult<OrderSummary>.Fail(400, validationError);
                }
                card = command.Card;
            }
            else
            {
                return PaymentOperationResult<OrderSummary>.Fail(400, "Provide either card details or a saved paymentMethodId.");
            }

            PayPalAuthorizationResult authorization;
            try
            {
                authorization = await _payPalClient.CreateAuthorizedOrderAsync(
                    vaultId,
                    card,
                    payment.Amount,
                    payment.Currency,
                    order.Id,
                    cancellationToken);
            }
            catch (PayPalException ex)
            {
                payment.RecordFailure(ex.Message);
                await _context.SaveChangesAsync(cancellationToken);
                _logger.LogWarning("PayPal authorization failed for order {OrderId}: {Issue} {Message}", order.Id, ex.Issue, ex.Message);
                return PaymentOperationResult<OrderSummary>.Fail(MapPayPalStatus(ex), BuildPayPalErrorMessage("PayPal authorization failed", ex), ex.Issue);
            }

            if (authorization.Amount.HasValue && authorization.Amount.Value != payment.Amount)
            {
                return PaymentOperationResult<OrderSummary>.Fail(502,
                    $"PayPal authorized {authorization.Amount.Value.ToString("0.00", CultureInfo.InvariantCulture)} {authorization.Currency} but the order total is {payment.Amount.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency}.");
            }

            payment.MarkAuthorized(authorization.PayPalOrderId, authorization.AuthorizationId, authorization.AuthorizationStatus, authorization.ExpirationTime);
            order.SetPaymentStatus(PaymentStatuses.Authorized);
            await _context.SaveChangesAsync(cancellationToken);

            var summary = BuildOrderSummary(order, payment, new List<PaymentRefund>());
            return PaymentOperationResult<OrderSummary>.Ok(summary);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PaymentOperationResult<OrderSummary>> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                return PaymentOperationResult<OrderSummary>.Fail(404, "Order not found.");
            }

            var payment = await LoadPaymentAsync(orderId, cancellationToken);
            if (payment is null)
            {
                return PaymentOperationResult<OrderSummary>.Fail(409, "Order has no payment record.");
            }

            if (order.FulfilmentStatus == FulfilmentStatuses.Fulfilled ||
                payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            {
                var existing = await BuildOrderSummaryWithRefundsAsync(order, payment, cancellationToken);
                return PaymentOperationResult<OrderSummary>.Ok(existing);
            }

            if (order.FulfilmentStatus == FulfilmentStatuses.Cancelled || payment.Status == PaymentStatuses.Voided)
            {
                return PaymentOperationResult<OrderSummary>.Fail(409, "This order was cancelled and cannot be fulfilled.");
            }

            if (payment.Status != PaymentStatuses.Authorized || string.IsNullOrWhiteSpace(payment.PayPalAuthorizationId))
            {
                return PaymentOperationResult<OrderSummary>.Fail(409, "The order must be authorized (paid) before it can be fulfilled.");
            }

            if (payment.AuthorizationExpiresAt.HasValue && payment.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow)
            {
                var reauthorizationError = await ReauthorizeForFulfilmentAsync(order, payment, cancellationToken);
                if (reauthorizationError is not null)
                {
                    return reauthorizationError;
                }
            }

            PayPalCaptureResult capture;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    payment.PayPalAuthorizationId!,
                    payment.Amount,
                    payment.Currency,
                    order.Id,
                    cancellationToken);
            }
            catch (PayPalException ex) when (IsAuthorizationExpired(ex))
            {
                var reauthorizationError = await ReauthorizeForFulfilmentAsync(order, payment, cancellationToken);
                if (reauthorizationError is not null)
                {
                    return reauthorizationError;
                }

                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(
                        payment.PayPalAuthorizationId!,
                        payment.Amount,
                        payment.Currency,
                        order.Id,
                        cancellationToken);
                }
                catch (PayPalException retryEx)
                {
                    payment.RecordFailure(retryEx.Message);
                    await _context.SaveChangesAsync(cancellationToken);
                    _logger.LogWarning("PayPal capture retry failed for order {OrderId}: {Issue} {Message}", order.Id, retryEx.Issue, retryEx.Message);
                    return PaymentOperationResult<OrderSummary>.Fail(MapPayPalStatus(retryEx), BuildPayPalErrorMessage("PayPal capture failed after reauthorization", retryEx), retryEx.Issue);
                }
            }
            catch (PayPalException ex)
            {
                payment.RecordFailure(ex.Message);
                await _context.SaveChangesAsync(cancellationToken);
                _logger.LogWarning("PayPal capture failed for order {OrderId}: {Issue} {Message}", order.Id, ex.Issue, ex.Message);
                return PaymentOperationResult<OrderSummary>.Fail(MapPayPalStatus(ex), BuildPayPalErrorMessage("PayPal capture failed", ex), ex.Issue);
            }

            payment.MarkCaptured(capture.Id, capture.Status, capture.CapturedAmount, capture.Fee, capture.NetAmount, capture.CapturedAt);
            order.MarkFulfilled();
            order.SetPaymentStatus(payment.Status);
            await _context.SaveChangesAsync(cancellationToken);

            var summary = BuildOrderSummary(order, payment, new List<PaymentRefund>());
            return PaymentOperationResult<OrderSummary>.Ok(summary);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PaymentOperationResult<OrderSummary>> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                return PaymentOperationResult<OrderSummary>.Fail(404, "Order not found.");
            }

            var payment = await LoadPaymentAsync(orderId, cancellationToken);
            if (order.FulfilmentStatus == FulfilmentStatuses.Cancelled || payment?.Status == PaymentStatuses.Voided)
            {
                var existing = payment is null
                    ? BuildOrderSummary(order, null, new List<PaymentRefund>())
                    : await BuildOrderSummaryWithRefundsAsync(order, payment, cancellationToken);
                return PaymentOperationResult<OrderSummary>.Ok(existing);
            }

            if (order.FulfilmentStatus == FulfilmentStatuses.Fulfilled ||
                payment is not null && payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            {
                return PaymentOperationResult<OrderSummary>.Fail(409, "This order has already been fulfilled and captured; use a refund instead of cancelling.");
            }

            if (payment is not null && payment.Status == PaymentStatuses.Authorized && !string.IsNullOrWhiteSpace(payment.PayPalAuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(payment.PayPalAuthorizationId!, order.Id, cancellationToken);
                }
                catch (PayPalException ex) when (IsAlreadyVoidedOrExpired(ex))
                {
                    // PayPal reports the hold is already released; treat cancellation as successful.
                }
                catch (PayPalException ex) when (IsAlreadyCaptured(ex))
                {
                    return PaymentOperationResult<OrderSummary>.Fail(409,
                        "PayPal reports the payment has already been captured and cannot be cancelled; use a refund instead.");
                }
                catch (PayPalException ex)
                {
                    _logger.LogWarning("PayPal void failed for order {OrderId}: {Issue} {Message}", order.Id, ex.Issue, ex.Message);
                    return PaymentOperationResult<OrderSummary>.Fail(MapPayPalStatus(ex), BuildPayPalErrorMessage("PayPal cancellation failed", ex), ex.Issue);
                }
            }

            if (payment is not null)
            {
                payment.MarkVoided();
                order.SetPaymentStatus(PaymentStatuses.Voided);
            }
            else
            {
                order.SetPaymentStatus(PaymentStatuses.Voided);
            }
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);

            var summary = BuildOrderSummary(order, payment, new List<PaymentRefund>());
            return PaymentOperationResult<OrderSummary>.Ok(summary);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PaymentOperationResult<RefundSummary>> RefundOrderAsync(RefundOrderCommand command, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(command.OrderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(command.OrderId, cancellationToken);
            if (order is null || (!command.IsAdministrator && !string.Equals(order.BuyerId, command.CallerId, StringComparison.Ordinal)))
            {
                return PaymentOperationResult<RefundSummary>.Fail(404, "Order not found.");
            }

            if (string.IsNullOrWhiteSpace(command.IdempotencyKey))
            {
                return PaymentOperationResult<RefundSummary>.Fail(400, "An idempotencyKey is required for refunds.");
            }

            var payment = await LoadPaymentAsync(order.Id, cancellationToken);
            if (payment is null)
            {
                return PaymentOperationResult<RefundSummary>.Fail(409, "Order has no payment record.");
            }

            var existingRefund = await _context.PaymentRefunds
                .FirstOrDefaultAsync(r => r.PaymentId == payment.Id && r.IdempotencyKey == command.IdempotencyKey, cancellationToken);
            if (existingRefund is not null)
            {
                return PaymentOperationResult<RefundSummary>.Ok(BuildRefundSummary(existingRefund, payment));
            }

            if (payment.Status is not (PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded))
            {
                if (payment.Status == PaymentStatuses.Refunded)
                {
                    return PaymentOperationResult<RefundSummary>.Fail(409, "The payment has already been fully refunded.");
                }
                return PaymentOperationResult<RefundSummary>.Fail(409, "Refunds are only possible after the order has been fulfilled and the payment captured.");
            }

            if (string.IsNullOrWhiteSpace(payment.PayPalCaptureId))
            {
                return PaymentOperationResult<RefundSummary>.Fail(409, "The payment has no PayPal capture id to refund.");
            }

            var remaining = payment.RemainingRefundableAmount();
            if (remaining <= 0)
            {
                return PaymentOperationResult<RefundSummary>.Fail(409, "The payment has already been fully refunded.");
            }

            var amount = command.Amount ?? remaining;
            if (amount <= 0)
            {
                return PaymentOperationResult<RefundSummary>.Fail(400, "The refund amount must be greater than zero.");
            }
            if (decimal.Round(amount, 2) != amount)
            {
                return PaymentOperationResult<RefundSummary>.Fail(400, "The refund amount must have at most two decimal places.");
            }
            if (amount > remaining)
            {
                return PaymentOperationResult<RefundSummary>.Fail(400,
                    $"Refund amount {amount.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency} exceeds the remaining refundable amount of {remaining.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency}.");
            }

            PayPalRefundResult refundResult;
            try
            {
                refundResult = await _payPalClient.RefundCaptureAsync(
                    payment.PayPalCaptureId!,
                    amount,
                    payment.Currency,
                    order.Id,
                    command.IdempotencyKey,
                    command.Reason,
                    cancellationToken);
            }
            catch (PayPalException ex) when (IsFullyRefunded(ex))
            {
                return PaymentOperationResult<RefundSummary>.Fail(409, "PayPal reports the capture has already been fully refunded.");
            }
            catch (PayPalException ex)
            {
                _logger.LogWarning("PayPal refund failed for order {OrderId}: {Issue} {Message}", order.Id, ex.Issue, ex.Message);
                return PaymentOperationResult<RefundSummary>.Fail(MapPayPalStatus(ex), BuildPayPalErrorMessage("PayPal refund failed", ex), ex.Issue);
            }

            var refund = new PaymentRefund(
                payment.Id,
                order.Id,
                order.BuyerId,
                command.IdempotencyKey,
                payment.Currency,
                amount,
                refundResult.Id,
                string.IsNullOrWhiteSpace(refundResult.Status) ? "COMPLETED" : refundResult.Status);
            _context.PaymentRefunds.Add(refund);
            payment.AddRefund(amount);
            order.SetPaymentStatus(payment.Status);
            await _context.SaveChangesAsync(cancellationToken);

            return PaymentOperationResult<RefundSummary>.Ok(BuildRefundSummary(refund, payment), 201);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PaymentOperationResult<List<OrderSummary>>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            return PaymentOperationResult<List<OrderSummary>>.Fail(401, "The caller identity could not be determined.");
        }

        var orders = await _context.Orders
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.Id)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.Payments.Where(p => orderIds.Contains(p.OrderId)).ToListAsync(cancellationToken);
        var refunds = await _context.PaymentRefunds.Where(r => orderIds.Contains(r.OrderId)).OrderBy(r => r.Id).ToListAsync(cancellationToken);

        var result = orders.Select(order =>
        {
            var payment = payments.FirstOrDefault(p => p.OrderId == order.Id);
            var orderRefunds = refunds.Where(r => r.OrderId == order.Id).ToList();
            return BuildOrderSummary(order, payment, orderRefunds);
        }).ToList();

        return PaymentOperationResult<List<OrderSummary>>.Ok(result);
    }

    public async Task<PaymentOperationResult<ReconciliationReport>> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            return PaymentOperationResult<ReconciliationReport>.Fail(400, "'from' must be earlier than or equal to 'to'.");
        }

        List<PayPalTransactionRecord> payPalTransactions;
        try
        {
            payPalTransactions = await _payPalClient.SearchTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning("PayPal transaction search failed: {Issue} {Message}", ex.Issue, ex.Message);
            return PaymentOperationResult<ReconciliationReport>.Fail(MapPayPalStatus(ex), BuildPayPalErrorMessage("PayPal transaction search failed", ex), ex.Issue);
        }

        var orders = await _context.Orders
            .Where(o => o.OrderDate >= from && o.OrderDate <= to)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .OrderBy(o => o.Id)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.Payments.Where(p => orderIds.Contains(p.OrderId)).ToListAsync(cancellationToken);
        var refunds = await _context.PaymentRefunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(cancellationToken);

        var eshopRecords = orders.Select(order =>
        {
            var payment = payments.FirstOrDefault(p => p.OrderId == order.Id);
            return new EshopPaymentRecord
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                OrderDate = order.OrderDate,
                PaymentStatus = order.PaymentStatus,
                FulfilmentStatus = order.FulfilmentStatus,
                Currency = payment?.Currency ?? _options.ResolveCurrency(),
                OrderTotal = order.Total(),
                CapturedAmount = payment?.CapturedAmount,
                RefundedAmount = payment?.RefundedAmount ?? 0m,
                PayPalOrderId = payment?.PayPalOrderId,
                PayPalAuthorizationId = payment?.PayPalAuthorizationId,
                PayPalCaptureId = payment?.PayPalCaptureId
            };
        }).ToList();

        var orderLookup = eshopRecords.ToDictionary(r => r.OrderId);
        var paypalIdToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            var payment = payments.FirstOrDefault(p => p.OrderId == order.Id);
            if (payment is not null)
            {
                AddMapping(paypalIdToOrder, payment.PayPalOrderId, order.Id);
                AddMapping(paypalIdToOrder, payment.PayPalAuthorizationId, order.Id);
                AddMapping(paypalIdToOrder, payment.PayPalCaptureId, order.Id);
            }
            foreach (var refund in refunds.Where(r => r.OrderId == order.Id))
            {
                AddMapping(paypalIdToOrder, refund.PayPalRefundId, order.Id);
            }
        }

        foreach (var transaction in payPalTransactions)
        {
            int? matchedOrderId = null;
            if (TryExtractOrderId(transaction.CustomField, out var customOrderId))
            {
                matchedOrderId = customOrderId;
            }
            else if (TryExtractOrderId(transaction.InvoiceId, out var invoiceOrderId))
            {
                matchedOrderId = invoiceOrderId;
            }
            else if (!string.IsNullOrWhiteSpace(transaction.TransactionId) && paypalIdToOrder.TryGetValue(transaction.TransactionId, out var mapped))
            {
                matchedOrderId = mapped;
            }
            else if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) && paypalIdToOrder.TryGetValue(transaction.PayPalReferenceId, out var mappedRef))
            {
                matchedOrderId = mappedRef;
            }

            if (matchedOrderId.HasValue && orderLookup.TryGetValue(matchedOrderId.Value, out var matchedOrder))
            {
                transaction.MatchedOrderId = matchedOrderId;
                transaction.Matched = true;
                matchedOrder.MatchedPayPalTransactionIds.Add(transaction.TransactionId);
            }
            else
            {
                transaction.Matched = false;
            }
        }

        foreach (var eshopRecord in eshopRecords)
        {
            eshopRecord.Matched = eshopRecord.MatchedPayPalTransactionIds.Count > 0;
        }

        var report = new ReconciliationReport
        {
            From = from.ToString("o", CultureInfo.InvariantCulture),
            To = to.ToString("o", CultureInfo.InvariantCulture),
            PayPalTransactions = payPalTransactions,
            UnmatchedPayPalTransactions = payPalTransactions.Where(t => !t.Matched).ToList(),
            EshopOrders = eshopRecords,
            UnmatchedEshopOrders = eshopRecords.Where(o => !o.Matched).ToList()
        };

        return PaymentOperationResult<ReconciliationReport>.Ok(report);
    }

    public async Task<PaymentOperationResult<PaymentMethodSummary>> SavePaymentMethodAsync(string buyerId, CardInput card, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            return PaymentOperationResult<PaymentMethodSummary>.Fail(401, "The caller identity could not be determined.");
        }

        var validationError = ValidateCard(card);
        if (validationError is not null)
        {
            return PaymentOperationResult<PaymentMethodSummary>.Fail(400, validationError);
        }

        PayPalPaymentTokenResult token;
        try
        {
            token = await _payPalClient.CreatePaymentTokenAsync(card, BuildMerchantCustomerId(buyerId), cancellationToken);
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning("PayPal vault token creation failed for shopper: {Issue} {Message}", ex.Issue, ex.Message);
            return PaymentOperationResult<PaymentMethodSummary>.Fail(MapPayPalStatus(ex), BuildPayPalErrorMessage("Saving the card failed", ex), ex.Issue);
        }

        var digits = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        var last4 = token.Last4 ?? (digits.Length >= 4 ? digits.Substring(digits.Length - 4) : digits);
        var expiry = token.Expiry ?? card.Expiry;
        var saved = new SavedPaymentMethod(buyerId, token.Id, token.Brand, last4, expiry, token.CardholderName ?? card.CardholderName);
        _context.SavedPaymentMethods.Add(saved);
        await _context.SaveChangesAsync(cancellationToken);

        return PaymentOperationResult<PaymentMethodSummary>.Ok(BuildPaymentMethodSummary(saved), 201);
    }

    public async Task<PaymentOperationResult<List<PaymentMethodSummary>>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            return PaymentOperationResult<List<PaymentMethodSummary>>.Fail(401, "The caller identity could not be determined.");
        }

        var methods = await _context.SavedPaymentMethods
            .Where(m => m.BuyerId == buyerId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);

        return PaymentOperationResult<List<PaymentMethodSummary>>.Ok(methods.Select(BuildPaymentMethodSummary).ToList());
    }

    public async Task<PaymentOperationResult<bool>> DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            return PaymentOperationResult<bool>.Fail(401, "The caller identity could not be determined.");
        }

        var saved = await _context.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);
        if (saved is null)
        {
            return PaymentOperationResult<bool>.Fail(404, "Saved payment method not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(saved.ProviderPaymentTokenId, cancellationToken);
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning("PayPal vault token deletion failed for payment method {PaymentMethodId}: {Issue} {Message}", paymentMethodId, ex.Issue, ex.Message);
            return PaymentOperationResult<bool>.Fail(MapPayPalStatus(ex), BuildPayPalErrorMessage("Deleting the saved card failed", ex), ex.Issue);
        }

        _context.SavedPaymentMethods.Remove(saved);
        await _context.SaveChangesAsync(cancellationToken);
        return PaymentOperationResult<bool>.Ok(true);
    }

    private async Task<PaymentOperationResult<OrderSummary>?> ReauthorizeForFulfilmentAsync(Order order, Payment payment, CancellationToken cancellationToken)
    {
        try
        {
            var reauthorized = await _payPalClient.ReauthorizeAsync(
                payment.PayPalAuthorizationId!,
                payment.Amount,
                payment.Currency,
                cancellationToken);

            payment.MarkReauthorized(reauthorized.AuthorizationId, reauthorized.AuthorizationStatus, reauthorized.ExpirationTime);
            await _context.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning("PayPal reauthorization failed for order {OrderId}: {Issue} {Message}", order.Id, ex.Issue, ex.Message);
            var message = BuildReauthorizationErrorMessage(payment, ex);
            payment.RecordFailure(message);
            await _context.SaveChangesAsync(cancellationToken);
            return PaymentOperationResult<OrderSummary>.Fail(409, message, ex.Issue);
        }
    }

    private static string BuildReauthorizationErrorMessage(Payment payment, PayPalException ex)
    {
        var authId = payment.PayPalAuthorizationId ?? "(unknown)";
        if (string.Equals(ex.Issue, "REAUTHORIZATION_TOO_SOON", StringComparison.OrdinalIgnoreCase))
        {
            return $"PayPal authorization {authId} is still inside its honor period and cannot be reauthorized yet. Retry fulfilment after the honor period, or cancel the order. PayPal said: {ex.Message}";
        }

        return $"PayPal authorization {authId} has expired and can no longer be renewed ({ex.Issue}: {ex.Message}). The order cannot be fulfilled with this authorization; cancel the order or collect a new payment from the shopper.";
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
    }

    private async Task<OrderSummary> BuildOrderSummaryWithRefundsAsync(Order order, Payment payment, CancellationToken cancellationToken)
    {
        var refunds = await _context.PaymentRefunds
            .Where(r => r.OrderId == order.Id)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
        return BuildOrderSummary(order, payment, refunds);
    }

    private OrderSummary BuildOrderSummary(Order order, Payment? payment, List<PaymentRefund> refunds)
    {
        return new OrderSummary
        {
            OrderId = order.Id,
            Id = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = payment?.Currency ?? _options.ResolveCurrency(),
            PaymentStatus = order.PaymentStatus,
            FulfilmentStatus = order.FulfilmentStatus,
            Items = order.OrderItems.Select(i => new OrderItemSummary
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units
            }).ToList(),
            Payment = payment is null ? null : BuildPaymentSummary(payment, refunds)
        };
    }

    private static PaymentSummary BuildPaymentSummary(Payment payment, List<PaymentRefund> refunds)
    {
        return new PaymentSummary
        {
            Id = payment.Id,
            OrderId = payment.OrderId,
            Provider = payment.Provider,
            Status = payment.Status,
            Currency = payment.Currency,
            Amount = payment.Amount,
            PayPalOrderId = payment.PayPalOrderId,
            PayPalAuthorizationId = payment.PayPalAuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            PayPalCaptureId = payment.PayPalCaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            Fee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            NetProceeds = payment.NetAmount,
            CapturedAt = payment.CapturedAt,
            RefundedAmount = payment.RefundedAmount,
            RefundableAmount = payment.RemainingRefundableAmount(),
            FailureMessage = payment.FailureMessage,
            CreatedAt = payment.CreatedAt,
            UpdatedAt = payment.UpdatedAt,
            Refunds = refunds.Select(r => BuildRefundSummary(r, payment)).ToList()
        };
    }

    private static RefundSummary BuildRefundSummary(PaymentRefund refund, Payment payment)
    {
        return new RefundSummary
        {
            RefundId = refund.Id,
            OrderId = refund.OrderId,
            PayPalRefundId = refund.PayPalRefundId,
            Currency = refund.Currency,
            Amount = refund.Amount,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            CreatedAt = refund.CreatedAt,
            RefundedAmount = payment.RefundedAmount,
            RemainingRefundableAmount = payment.RemainingRefundableAmount(),
            PaymentStatus = payment.Status
        };
    }

    private static PaymentMethodSummary BuildPaymentMethodSummary(SavedPaymentMethod method)
    {
        return new PaymentMethodSummary
        {
            PaymentMethodId = method.Id,
            Id = method.Id,
            Brand = method.Brand ?? string.Empty,
            Last4 = method.Last4 ?? string.Empty,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    private static string? ValidateCard(CardInput? card)
    {
        if (card is null)
        {
            return "Card details are required.";
        }

        var digits = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            return "Card number must contain between 13 and 19 digits.";
        }

        if (string.IsNullOrWhiteSpace(card.Expiry))
        {
            return "Card expiry is required.";
        }

        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (securityCode.Length < 3 || securityCode.Length > 4 || !securityCode.All(char.IsDigit))
        {
            return "Card security code must be 3 or 4 digits.";
        }

        return null;
    }

    private static string BuildMerchantCustomerId(string buyerId)
    {
        var chars = buyerId.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var sanitized = new string(chars).Trim('-');
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = "customer";
        }

        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(buyerId))).ToLowerInvariant();
        var suffix = hash.Substring(0, 8);
        var maxPrefixLength = Math.Max(1, 64 - suffix.Length - 1);
        if (sanitized.Length > maxPrefixLength)
        {
            sanitized = sanitized.Substring(0, maxPrefixLength);
        }
        return $"{sanitized}-{suffix}";
    }

    private static void AddMapping(Dictionary<string, int> map, string? key, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            map[key] = orderId;
        }
    }

    private static bool TryExtractOrderId(string? value, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        string? remainder = null;
        if (trimmed.StartsWith("eshop-order-", StringComparison.OrdinalIgnoreCase))
        {
            remainder = trimmed.Substring("eshop-order-".Length);
        }
        else if (trimmed.StartsWith("ESHOP-", StringComparison.OrdinalIgnoreCase))
        {
            remainder = trimmed.Substring("ESHOP-".Length);
        }
        else if (trimmed.StartsWith("order-", StringComparison.OrdinalIgnoreCase))
        {
            remainder = trimmed.Substring("order-".Length);
        }

        if (remainder is null)
        {
            return false;
        }

        var dashIndex = remainder.IndexOf('-');
        var idPart = dashIndex >= 0 ? remainder.Substring(0, dashIndex) : remainder;
        return int.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out orderId);
    }

    private static int MapPayPalStatus(PayPalException ex)
    {
        if (string.Equals(ex.Issue, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return 422;
        }
        return ex.StatusCode switch
        {
            400 or 422 => 400,
            404 => 404,
            409 => 409,
            401 or 403 => 502,
            _ => 502
        };
    }

    private static string BuildPayPalErrorMessage(string prefix, PayPalException ex)
    {
        var issuePart = string.IsNullOrWhiteSpace(ex.Issue) ? string.Empty : $" [{ex.Issue}]";
        return $"{prefix}: {ex.Message}{issuePart}";
    }

    private static bool IsAuthorizationExpired(PayPalException ex)
    {
        return string.Equals(ex.Issue, "AUTHORIZATION_EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedOrExpired(PayPalException ex)
    {
        return ex.Issue is "AUTHORIZATION_VOIDED" or "PREVIOUSLY_VOIDED" or "AUTHORIZATION_EXPIRED";
    }

    private static bool IsAlreadyCaptured(PayPalException ex)
    {
        return ex.Issue is "AUTHORIZATION_ALREADY_CAPTURED" or "CANNOT_BE_VOIDED" or "PREVIOUSLY_CAPTURED";
    }

    private static bool IsFullyRefunded(PayPalException ex)
    {
        return ex.Issue is "CAPTURE_FULLY_REFUNDED" or "CAPTURED_AMOUNT_FULLY_REFUNDED";
    }
}



