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
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly Regex InvoicePrefixRegex = new(
        @"^ESHOP-(?<orderId>\d+)(?:-|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptions<PayPalOptions> options,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _options = options.Value;
        _logger = logger;
    }

    public string Currency => _options.Currency;

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyCollection<OrderItemInput> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(400, "A signed-in shopper is required to place an order.");
        }
        if (items == null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one catalog item is required to place an order.");
        }

        var mergedItems = new List<OrderItemInput>();
        var quantities = new Dictionary<int, int>();
        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "Each order item must include a valid catalogItemId.");
            }
            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "Each order item must include a quantity greater than zero.");
            }

            if (quantities.TryGetValue(item.CatalogItemId, out var existing))
            {
                quantities[item.CatalogItemId] = existing + item.Quantity;
            }
            else
            {
                quantities[item.CatalogItemId] = item.Quantity;
                mergedItems.Add(item);
            }
        }

        var catalogIds = quantities.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(item => catalogIds.Contains(item.Id))
            .ToListAsync(cancellationToken);

        var orderItems = new List<OrderItem>();
        foreach (var input in mergedItems)
        {
            var catalogItem = catalogItems.FirstOrDefault(item => item.Id == input.CatalogItemId);
            if (catalogItem == null)
            {
                throw new PaymentOperationException(
                    400,
                    $"Catalog item {input.CatalogItemId} was not found.");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var orderedItem = new CatalogItemOrdered(
                catalogItem.Id,
                catalogItem.Name,
                pictureUri);
            orderItems.Add(new OrderItem(orderedItem, catalogItem.Price, quantities[input.CatalogItemId]));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        return order;
    }

    public async Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        CardInput? card,
        string? savedPaymentMethodId,
        CancellationToken cancellationToken = default)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new NotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentOperationException(409, $"Order {orderId} is cancelled and cannot be paid.");
        }

        var payment = order.Payment;
        if (order.Status == OrderStatus.Fulfilled ||
            payment?.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            throw new PaymentOperationException(409, $"Order {orderId} has already been fulfilled and captured.");
        }

        if (payment != null &&
            payment.Status == PaymentStatus.Authorized &&
            !string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            return order;
        }

        if (payment != null && payment.Status == PaymentStatus.Voided)
        {
            throw new PaymentOperationException(409, $"Order {orderId} payment has been voided.");
        }

        SavedPaymentMethod? savedPaymentMethod = null;
        if (!string.IsNullOrWhiteSpace(savedPaymentMethodId))
        {
            savedPaymentMethod = await FindSavedPaymentMethodAsync(
                buyerId,
                savedPaymentMethodId!,
                cancellationToken);
            if (savedPaymentMethod == null)
            {
                throw new NotFoundException(
                    $"Saved payment method {savedPaymentMethodId} was not found for the signed-in shopper.");
            }
        }
        else if (card == null)
        {
            throw new PaymentOperationException(
                400,
                "Provide card details or a paymentMethodId for a saved card to pay for the order.");
        }

        var currency = GetConfiguredCurrency();
        var amount = order.Total();
        if (amount <= 0m)
        {
            throw new PaymentOperationException(400, $"Order {orderId} total must be greater than zero.");
        }

        if (payment == null)
        {
            payment = new Payment(order.Id, currency, amount);
            order.AttachPayment(payment);
            _context.Payments.Add(payment);
            await _context.SaveChangesAsync(cancellationToken);
        }

        var attemptNumber = payment.AuthorizationAttempt + 1;
        var requestId = $"{payment.InvoiceReference}-auth-{attemptNumber}";
        payment.BeginAuthorizationAttempt(requestId);
        await _context.SaveChangesAsync(cancellationToken);

        var payPalRequest = BuildCreateOrderRequest(order, payment, card, savedPaymentMethod);
        PayPalOrderResult result;
        try
        {
            result = await _payPalClient.CreateOrderAsync(payPalRequest, requestId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            payment.MarkAuthorizationFailed(ex.Message);
            await _context.SaveChangesAsync(cancellationToken);
            throw MapPayPalException(ex, "authorization");
        }

        if (!result.RequiresPayerAction &&
            string.IsNullOrWhiteSpace(result.AuthorizationId) &&
            !string.IsNullOrWhiteSpace(result.Id))
        {
            try
            {
                var details = await _payPalClient.GetOrderAsync(result.Id, cancellationToken);
                if (!string.IsNullOrWhiteSpace(details.AuthorizationId) || details.RequiresPayerAction)
                {
                    result = details;
                }
            }
            catch (PayPalApiException ex)
            {
                _logger.LogDebug(
                    "Could not fetch PayPal order {PayPalOrderId} details after minimal create response: {Message}",
                    result.Id,
                    ex.Message);
            }
        }

        if (result.RequiresPayerAction)
        {
            payment.MarkAuthorizationFailed("PayPal requires additional shopper approval.");
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(
                409,
                "PayPal requires the shopper to approve the payment in a browser (3D Secure/payer action). " +
                "This API cannot complete that browser approval, so the order was not authorized.",
                "PAYER_ACTION_REQUIRED");
        }

        if (string.IsNullOrWhiteSpace(result.AuthorizationId))
        {
            payment.MarkAuthorizationFailed("PayPal did not return an authorization id.");
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(
                502,
                "PayPal did not return an authorization for the card payment.",
                "MISSING_AUTHORIZATION");
        }

        payment.RecordAuthorization(
            result.Id,
            result.AuthorizationId!,
            result.AuthorizationStatus ?? "CREATED",
            result.AuthorizedAmount ?? amount,
            result.AuthorizationExpiresAt,
            savedPaymentMethod?.Id);
        order.MarkAuthorized();
        await _context.SaveChangesAsync(cancellationToken);

        return order;
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new NotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentOperationException(409, $"Order {orderId} is cancelled and cannot be fulfilled.");
        }

        var payment = order.Payment;
        if (payment == null)
        {
            throw new PaymentOperationException(
                409,
                $"Order {orderId} has not been paid or authorized and cannot be fulfilled.");
        }

        if (payment.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded ||
            (order.Status == OrderStatus.Fulfilled && !string.IsNullOrWhiteSpace(payment.CaptureId)))
        {
            if (order.Status != OrderStatus.Fulfilled)
            {
                order.MarkFulfilled();
                await _context.SaveChangesAsync(cancellationToken);
            }
            return order;
        }

        if (payment.Status == PaymentStatus.Voided)
        {
            throw new PaymentOperationException(
                409,
                $"Order {orderId} payment authorization was voided and cannot be captured.");
        }

        if (payment.Status != PaymentStatus.Authorized ||
            string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            throw new PaymentOperationException(
                409,
                $"Order {orderId} does not have an active payment authorization to capture.");
        }

        var reauthorized = false;
        if (IsAuthorizationExpired(payment))
        {
            await ReauthorizeOrThrowAsync(order, payment, cancellationToken);
            reauthorized = true;
        }

        PayPalCaptureResult capture;
        try
        {
            capture = await TryCaptureAsync(order, payment, cancellationToken);
        }
        catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex) && !reauthorized)
        {
            _logger.LogWarning(
                "Capture for order {OrderId} reported an expired authorization; attempting renewal.",
                order.Id);
            await ReauthorizeOrThrowAsync(order, payment, cancellationToken);
            try
            {
                capture = await TryCaptureAsync(order, payment, cancellationToken);
            }
            catch (PayPalApiException retryEx)
            {
                throw MapPayPalException(retryEx, "capture");
            }
        }
        catch (PayPalApiException ex)
        {
            if (IsAlreadyCapturedError(ex) && !string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                order.MarkFulfilled();
                await _context.SaveChangesAsync(cancellationToken);
                return order;
            }
            throw MapPayPalException(ex, "capture");
        }

        if ((capture.PayPalFee == null || capture.NetAmount == null) &&
            !string.IsNullOrWhiteSpace(capture.Id))
        {
            try
            {
                var details = await _payPalClient.GetCaptureAsync(capture.Id, cancellationToken);
                capture.CapturedAmount = details.CapturedAmount ?? capture.CapturedAmount;
                capture.PayPalFee = details.PayPalFee ?? capture.PayPalFee;
                capture.NetAmount = details.NetAmount ?? capture.NetAmount;
                capture.Status = details.Status ?? capture.Status;
            }
            catch (PayPalApiException ex)
            {
                _logger.LogDebug(
                    "Could not fetch PayPal capture {CaptureId} details after minimal capture response: {Message}",
                    capture.Id,
                    ex.Message);
            }
        }

        if (string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                422,
                $"PayPal could not capture order {orderId}; capture status was {capture.Status}.",
                "CAPTURE_FAILED");
        }

        payment.RecordCapture(
            capture.Id,
            capture.Status ?? "COMPLETED",
            capture.CapturedAmount ?? payment.Amount,
            capture.PayPalFee,
            capture.NetAmount);
        order.MarkFulfilled();
        await _context.SaveChangesAsync(cancellationToken);

        return order;
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new NotFoundException($"Order {orderId} was not found.");
        }

        var payment = order.Payment;
        if (order.Status == OrderStatus.Fulfilled ||
            payment?.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            throw new PaymentOperationException(
                409,
                $"Order {orderId} is already fulfilled and captured; use refunds instead of cancelling.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return order;
        }

        if (payment != null &&
            payment.Status == PaymentStatus.Authorized &&
            !string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            var requestId = $"{payment.InvoiceReference}-void-{payment.AuthorizationAttempt}";
            try
            {
                await _payPalClient.VoidAuthorizationAsync(payment.AuthorizationId!, requestId, cancellationToken);
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedOrExpiredError(ex))
            {
                _logger.LogInformation(
                    "PayPal authorization for order {OrderId} was already voided or expired.",
                    order.Id);
            }
            catch (PayPalApiException ex) when (IsAlreadyCapturedError(ex))
            {
                throw new PaymentOperationException(
                    409,
                    $"Order {orderId} authorization has already been captured and cannot be voided; use refunds instead.",
                    "AUTHORIZATION_ALREADY_CAPTURED");
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "void authorization");
            }

            payment.RecordVoid("VOIDED");
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }

        if (payment != null && payment.Status is PaymentStatus.AwaitingPayment or PaymentStatus.Failed)
        {
            payment.RecordVoid("VOIDED");
        }
        order.MarkCancelled();
        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<(Order Order, Refund Refund, bool Created)> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "An idempotencyKey is required for refunds.");
        }

        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new NotFoundException($"Order {orderId} was not found.");
        }

        var payment = order.Payment;
        if (payment == null)
        {
            throw new PaymentOperationException(409, $"Order {orderId} has no payment to refund.");
        }

        if (string.IsNullOrWhiteSpace(payment.CaptureId) ||
            payment.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
        {
            throw new PaymentOperationException(
                409,
                $"Order {orderId} has not been fulfilled and captured; refunds are only available after fulfilment.");
        }

        var existing = payment.Refunds.FirstOrDefault(
            refund => string.Equals(refund.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing != null)
        {
            return (order, existing, false);
        }

        var remaining = payment.RemainingRefundableAmount();
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(
                409,
                $"Order {orderId} has already been fully refunded; no refundable amount remains.");
        }

        decimal refundAmount;
        decimal? payPalRefundAmount;
        if (amount.HasValue)
        {
            if (amount.Value <= 0m)
            {
                throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
            }
            if (amount.Value > remaining)
            {
                throw new PaymentOperationException(
                    400,
                    $"Refund amount {amount.Value.ToString(CultureInfo.InvariantCulture)} exceeds the remaining refundable amount " +
                    $"{remaining.ToString(CultureInfo.InvariantCulture)} for order {orderId}.");
            }

            refundAmount = amount.Value;
            payPalRefundAmount = amount.Value >= remaining ? null : amount.Value;
        }
        else
        {
            refundAmount = remaining;
            payPalRefundAmount = null;
        }

        var requestId = BuildRefundRequestId(payment.InvoiceReference, idempotencyKey);
        PayPalRefundResult result;
        try
        {
            result = await _payPalClient.RefundCaptureAsync(
                payment.CaptureId!,
                payment.Currency,
                payPalRefundAmount,
                requestId,
                reason,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "refund");
        }

        var refundedAmount = result.Amount ?? refundAmount;
        var refund = payment.RecordRefund(
            string.IsNullOrWhiteSpace(result.Id) ? null : result.Id,
            idempotencyKey,
            refundedAmount,
            result.Status ?? "COMPLETED",
            reason);
        _context.Refunds.Add(refund);
        await _context.SaveChangesAsync(cancellationToken);

        return (order, refund, true);
    }

    public async Task<IReadOnlyList<Order>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        return await _context.Orders
            .Where(order => order.BuyerId == buyerId)
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Payment)
                .ThenInclude(payment => payment!.Refunds)
            .OrderByDescending(order => order.OrderDate)
            .ThenByDescending(order => order.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (fromUtc > toUtc)
        {
            throw new PaymentOperationException(400, "'from' must be earlier than or equal to 'to'.");
        }

        IReadOnlyList<PayPalTransactionRecord> transactions;
        try
        {
            transactions = await _payPalClient.SearchTransactionsAsync(fromUtc, toUtc, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "transaction search");
        }

        var orders = await _context.Orders
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Payment)
                .ThenInclude(payment => payment!.Refunds)
            .Where(order => (order.OrderDate >= fromUtc && order.OrderDate <= toUtc) || order.Payment != null)
            .ToListAsync(cancellationToken);

        var knownPayPalIds = new Dictionary<string, (int OrderId, string Reason)>(StringComparer.Ordinal);
        var invoiceIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ordersById = orders.ToDictionary(order => order.Id);
        foreach (var order in orders)
        {
            var payment = order.Payment;
            if (payment == null)
            {
                continue;
            }

            AddKnownId(knownPayPalIds, payment.PayPalOrderId, order.Id, "paypalOrderId");
            AddKnownId(knownPayPalIds, payment.AuthorizationId, order.Id, "authorizationId");
            AddKnownId(knownPayPalIds, payment.CaptureId, order.Id, "captureId");
            for (var attempt = 1; attempt <= Math.Max(payment.AuthorizationAttempt, 1); attempt++)
            {
                invoiceIds[$"{payment.InvoiceReference}-{attempt}"] = order.Id;
            }
            foreach (var refund in payment.Refunds)
            {
                AddKnownId(knownPayPalIds, refund.PayPalRefundId, order.Id, "refundId");
            }
        }

        var matchedOrderIds = new HashSet<int>();
        var matched = new List<ReconciliationMatch>();
        var unmatchedPayPal = new List<PayPalTransactionRecord>();
        foreach (var transaction in transactions)
        {
            var match = MatchTransaction(transaction, knownPayPalIds, invoiceIds, ordersById);
            if (match.HasValue)
            {
                matchedOrderIds.Add(match.Value.OrderId);
                matched.Add(new ReconciliationMatch
                {
                    TransactionId = transaction.TransactionId,
                    PayPalReferenceId = transaction.PayPalReferenceId,
                    TransactionEventCode = transaction.TransactionEventCode,
                    OrderId = match.Value.OrderId,
                    MatchReason = match.Value.Reason
                });
            }
            else
            {
                unmatchedPayPal.Add(transaction);
            }
        }

        var reportOrders = orders
            .Where(order =>
                (order.OrderDate >= fromUtc && order.OrderDate <= toUtc) ||
                matchedOrderIds.Contains(order.Id))
            .OrderBy(order => order.OrderDate)
            .ThenBy(order => order.Id)
            .ToList();

        var unmatchedOrders = reportOrders
            .Where(order => order.Payment != null &&
                HasPayPalState(order.Payment) &&
                !matchedOrderIds.Contains(order.Id))
            .ToList();

        return new ReconciliationReport
        {
            From = fromUtc,
            To = toUtc,
            PayPalTransactions = transactions.ToList(),
            Matched = matched,
            UnmatchedPayPalTransactions = unmatchedPayPal,
            Orders = reportOrders,
            UnmatchedOrders = unmatchedOrders
        };
    }

    public async Task<SavedPaymentMethod> SavePaymentMethodAsync(
        string ownerId,
        CardInput card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(400, "A signed-in shopper is required to save a card.");
        }
        if (card == null)
        {
            throw new PaymentOperationException(400, "Card details are required.");
        }

        var vaultCard = new PayPalVaultCardRequest
        {
            Number = card.Number,
            Expiry = card.Expiry,
            Name = card.CardholderName,
            BillingAddress = ToPayPalBillingAddress(card.BillingAddress)
        };

        PayPalVaultResult setupResult;
        try
        {
            setupResult = await _payPalClient.CreateSetupTokenAsync(
                vaultCard,
                $"eshop-vault-setup-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "card vault setup");
        }

        if (string.Equals(setupResult.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                409,
                "PayPal requires the shopper to approve saving this card in a browser (3D Secure/payer action). " +
                "This API cannot complete that browser approval.",
                "PAYER_ACTION_REQUIRED");
        }

        PayPalVaultResult tokenResult;
        try
        {
            tokenResult = await _payPalClient.CreatePaymentTokenAsync(
                setupResult.Id,
                $"eshop-vault-token-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "card vaulting");
        }

        var last4 = !string.IsNullOrWhiteSpace(tokenResult.Last4)
            ? tokenResult.Last4!
            : (tokenResult.Last4 ?? setupResult.Last4 ?? card.Number[^Math.Min(4, card.Number.Length)..]);
        var brand = tokenResult.Brand ?? setupResult.Brand ?? "UNKNOWN";
        var expiry = tokenResult.Expiry ?? setupResult.Expiry ?? card.Expiry;
        var name = tokenResult.CardholderName ?? setupResult.CardholderName ?? card.CardholderName;

        var entity = new SavedPaymentMethod(
            ownerId,
            tokenResult.Id,
            tokenResult.CustomerId ?? setupResult.CustomerId,
            brand,
            last4,
            expiry,
            name);
        _context.SavedPaymentMethods.Add(entity);
        await _context.SaveChangesAsync(cancellationToken);
        return entity;
    }

    public async Task<IReadOnlyList<SavedPaymentMethod>> GetPaymentMethodsAsync(
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        return await _context.SavedPaymentMethods
            .Where(method => method.OwnerId == ownerId)
            .OrderByDescending(method => method.CreatedAt)
            .ThenByDescending(method => method.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(
        string ownerId,
        string paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodId))
        {
            throw new PaymentOperationException(400, "A paymentMethodId is required.");
        }

        var method = await FindSavedPaymentMethodAsync(ownerId, paymentMethodId, cancellationToken);
        if (method == null)
        {
            throw new NotFoundException($"Saved payment method {paymentMethodId} was not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(method.PayPalPaymentTokenId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "delete payment method");
        }

        _context.SavedPaymentMethods.Remove(method);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<SavedPaymentMethod?> FindSavedPaymentMethodAsync(
        string ownerId,
        string paymentMethodId,
        CancellationToken cancellationToken)
    {
        if (int.TryParse(paymentMethodId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            var byId = await _context.SavedPaymentMethods.FirstOrDefaultAsync(
                method => method.OwnerId == ownerId && method.Id == id,
                cancellationToken);
            if (byId != null)
            {
                return byId;
            }
        }

        return await _context.SavedPaymentMethods.FirstOrDefaultAsync(
            method => method.OwnerId == ownerId && method.PayPalPaymentTokenId == paymentMethodId,
            cancellationToken);
    }

    private PayPalCreateOrderRequest BuildCreateOrderRequest(
        Order order,
        Payment payment,
        CardInput? card,
        SavedPaymentMethod? savedPaymentMethod)
    {
        var cardSource = new PayPalCardSource();
        if (savedPaymentMethod != null)
        {
            cardSource.VaultId = savedPaymentMethod.PayPalPaymentTokenId;
        }
        else if (card != null)
        {
            cardSource.Number = card.Number;
            cardSource.Expiry = card.Expiry;
            cardSource.SecurityCode = card.SecurityCode;
            cardSource.Name = card.CardholderName;
            cardSource.BillingAddress = ToPayPalBillingAddress(card.BillingAddress);
        }

        var invoiceId = $"{payment.InvoiceReference}-{payment.AuthorizationAttempt}";
        return new PayPalCreateOrderRequest
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnit>
            {
                new()
                {
                    ReferenceId = "default",
                    InvoiceId = invoiceId,
                    CustomId = invoiceId,
                    Description = $"eShop order {order.Id}",
                    Amount = new PayPalMoney
                    {
                        CurrencyCode = payment.Currency,
                        Value = PayPalClient.FormatMoney(payment.Amount)
                    }
                }
            },
            PaymentSource = new PayPalPaymentSource { Card = cardSource }
        };
    }

    private static PayPalBillingAddress ToPayPalBillingAddress(BillingAddressInput? address)
    {
        return new PayPalBillingAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(address?.AddressLine1)
                ? "123 Main St."
                : address!.AddressLine1,
            AddressLine2 = string.IsNullOrWhiteSpace(address?.AddressLine2) ? null : address!.AddressLine2,
            City = string.IsNullOrWhiteSpace(address?.City) ? "San Jose" : address!.City,
            State = string.IsNullOrWhiteSpace(address?.State) ? "CA" : address!.State,
            PostalCode = string.IsNullOrWhiteSpace(address?.PostalCode) ? "95131" : address!.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(address?.CountryCode) ? "US" : address!.CountryCode!
        };
    }

    private async Task<PayPalCaptureResult> TryCaptureAsync(
        Order order,
        Payment payment,
        CancellationToken cancellationToken)
    {
        var attempt = payment.CaptureAttempt + 1;
        var requestId = $"{payment.InvoiceReference}-capture-{attempt}";
        payment.BeginCaptureAttempt(requestId);
        await _context.SaveChangesAsync(cancellationToken);
        return await _payPalClient.CaptureAuthorizationAsync(
            payment.AuthorizationId!,
            payment.Currency,
            payment.Amount,
            requestId,
            cancellationToken);
    }

    private async Task ReauthorizeOrThrowAsync(
        Order order,
        Payment payment,
        CancellationToken cancellationToken)
    {
        var requestId = $"{payment.InvoiceReference}-reauthorize-{payment.CaptureAttempt + 1}";
        try
        {
            var result = await _payPalClient.ReauthorizeAsync(
                payment.AuthorizationId!,
                payment.Currency,
                payment.Amount,
                requestId,
                cancellationToken);
            payment.RecordReauthorization(
                result.Id,
                result.Status ?? "CREATED",
                result.Amount,
                result.ExpirationTime);
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            _logger.LogWarning(
                "PayPal reauthorization for order {OrderId} failed: {Message}",
                order.Id,
                ex.Message);
            var paypalMessage = ex.Message.TrimEnd('.');
            throw new PaymentOperationException(
                409,
                $"The payment authorization for order {order.Id} is stale/expired and PayPal could not renew it: " +
                $"{paypalMessage}. The operator must obtain a new authorization from the shopper " +
                "(cancel this order and ask the shopper to place and pay for a new order).",
                "AUTHORIZATION_CANNOT_BE_RENEWED");
        }
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Payment)
                .ThenInclude(payment => payment!.Refunds)
            .FirstOrDefaultAsync(order => order.Id == orderId, cancellationToken);
    }

    private string GetConfiguredCurrency()
    {
        var currency = (_options.Currency ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentOperationException(
                500,
                "PayPal currency is not configured. Set PayPal:Currency.",
                "PAYPAL_CURRENCY_NOT_CONFIGURED");
        }
        return currency;
    }

    private static bool IsAuthorizationExpired(Payment payment)
    {
        return payment.AuthorizationExpiresAt.HasValue &&
            payment.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow;
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        return ex.HasIssueOrName("AUTHORIZATION_EXPIRED") ||
            ex.HasIssueOrName("AUTHORIZATION_VOIDED") ||
            ex.Message.Contains("expired", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedOrExpiredError(PayPalApiException ex)
    {
        return ex.HasIssueOrName("AUTHORIZATION_VOIDED") ||
            ex.HasIssueOrName("ALREADY_VOIDED") ||
            IsExpiredAuthorizationError(ex);
    }

    private static bool IsAlreadyCapturedError(PayPalApiException ex)
    {
        return ex.HasIssueOrName("AUTHORIZATION_ALREADY_CAPTURED") ||
            ex.Message.Contains("already captured", StringComparison.OrdinalIgnoreCase);
    }

    private static PaymentOperationException MapPayPalException(PayPalApiException ex, string operation)
    {
        var status = ex.StatusCode switch
        {
            400 => 400,
            404 => 404,
            409 => 409,
            422 => 422,
            _ => 502
        };
        return new PaymentOperationException(
            status,
            $"PayPal {operation} failed: {ex.Message}",
            ex.ErrorName);
    }

    private static string BuildRefundRequestId(string invoiceReference, string idempotencyKey)
    {
        var input = $"{invoiceReference}:{idempotencyKey}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{invoiceReference}-refund-{hex}";
    }

    private static void AddKnownId(
        Dictionary<string, (int OrderId, string Reason)> knownIds,
        string? payPalId,
        int orderId,
        string reason)
    {
        if (string.IsNullOrWhiteSpace(payPalId))
        {
            return;
        }
        knownIds[payPalId!] = (orderId, reason);
    }

    private static (int OrderId, string Reason)? MatchTransaction(
        PayPalTransactionRecord transaction,
        Dictionary<string, (int OrderId, string Reason)> knownPayPalIds,
        Dictionary<string, int> invoiceIds,
        Dictionary<int, Order> ordersById)
    {
        if (!string.IsNullOrWhiteSpace(transaction.TransactionId) &&
            knownPayPalIds.TryGetValue(transaction.TransactionId, out var byTransactionId))
        {
            return (byTransactionId.OrderId, byTransactionId.Reason);
        }

        if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) &&
            knownPayPalIds.TryGetValue(transaction.PayPalReferenceId!, out var byReferenceId))
        {
            return (byReferenceId.OrderId, byReferenceId.Reason);
        }

        if (!string.IsNullOrWhiteSpace(transaction.InvoiceId))
        {
            if (invoiceIds.TryGetValue(transaction.InvoiceId!, out var byInvoiceId))
            {
                return (byInvoiceId, "invoiceId");
            }

            var match = InvoicePrefixRegex.Match(transaction.InvoiceId!);
            if (match.Success &&
                int.TryParse(match.Groups["orderId"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var orderId) &&
                ordersById.TryGetValue(orderId, out var prefixInvoiceOrder) &&
                IsAmountConsistentWithOrder(transaction, prefixInvoiceOrder))
            {
                return (orderId, "invoiceId");
            }

            if (int.TryParse(transaction.InvoiceId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericInvoiceOrderId) &&
                ordersById.TryGetValue(numericInvoiceOrderId, out var numericInvoiceOrder) &&
                IsAmountConsistentWithOrder(transaction, numericInvoiceOrder))
            {
                return (numericInvoiceOrderId, "invoiceId");
            }
        }

        if (!string.IsNullOrWhiteSpace(transaction.CustomField))
        {
            var match = InvoicePrefixRegex.Match(transaction.CustomField!);
            if (match.Success &&
                int.TryParse(match.Groups["orderId"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var customOrderId) &&
                ordersById.TryGetValue(customOrderId, out var prefixCustomOrder) &&
                IsAmountConsistentWithOrder(transaction, prefixCustomOrder))
            {
                return (customOrderId, "customField");
            }

            if (int.TryParse(transaction.CustomField, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericCustomOrderId) &&
                ordersById.TryGetValue(numericCustomOrderId, out var numericCustomOrder) &&
                IsAmountConsistentWithOrder(transaction, numericCustomOrder))
            {
                return (numericCustomOrderId, "customField");
            }
        }

        return null;
    }

    private static bool IsAmountConsistentWithOrder(PayPalTransactionRecord transaction, Order order)
    {
        var expected = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var actual = decimal.Round(Math.Abs(transaction.Amount), 2, MidpointRounding.AwayFromZero);
        if (actual != expected)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(transaction.Currency) &&
            order.Payment != null &&
            !string.IsNullOrWhiteSpace(order.Payment.Currency) &&
            !string.Equals(transaction.Currency, order.Payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool HasPayPalState(Payment payment)
    {
        return !string.IsNullOrWhiteSpace(payment.PayPalOrderId) ||
            !string.IsNullOrWhiteSpace(payment.AuthorizationId) ||
            !string.IsNullOrWhiteSpace(payment.CaptureId) ||
            payment.Refunds.Any(refund => !string.IsNullOrWhiteSpace(refund.PayPalRefundId));
    }

    private static async Task<IDisposable> AcquireOrderLockAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new OrderLockReleaser(semaphore);
    }

    private sealed class OrderLockReleaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private int _released;

        public OrderLockReleaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _semaphore.Release();
            }
        }
    }
}
