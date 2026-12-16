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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.PayPal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class PaymentService : IPaymentService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalOptions _options;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> OrderLocks = new();

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptions<PayPalOptions> options,
        IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _options = options.Value;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderItemInput> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        if (items is null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one order item is required.");
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "Item quantities must be greater than zero.");
        }

        if (shippingAddress is null)
        {
            throw new PaymentOperationException(400, "A shipping address is required.");
        }

        var ids = items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => ids.Contains(c.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (catalogItems.Count != ids.Count)
        {
            var missingId = ids.First(id => catalogItems.All(c => c.Id != id));
            throw new PaymentOperationException(400, $"Catalog item {missingId} was not found.");
        }

        var catalogById = catalogItems.ToDictionary(c => c.Id);
        var orderItems = new List<OrderItem>();
        foreach (var requested in items)
        {
            var catalogItem = catalogById[requested.CatalogItemId];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, requested.Quantity));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        order.SetCurrency(EnsureCurrency());
        order.SetPaymentReference($"ESW-{Guid.NewGuid():N}", $"eshop-{Guid.NewGuid():N}");

        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Created order {OrderId} for buyer {BuyerId} with total {Total} {Currency}",
            order.Id,
            buyerId,
            order.Total(),
            order.Currency);

        return order;
    }

    public async Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        CardDetailsInput? card,
        int? paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        if (card is not null && paymentMethodId.HasValue)
        {
            throw new PaymentOperationException(400, "Provide either card details or a saved paymentMethodId, not both.");
        }

        if (card is null && !paymentMethodId.HasValue)
        {
            throw new PaymentOperationException(400, "Provide card details or a saved paymentMethodId.");
        }

        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.Status == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Voided)
            {
                throw new PaymentOperationException(409, "Cancelled orders cannot be paid.");
            }

            if (order.PaymentStatus is PaymentStatus.Authorized or PaymentStatus.Captured
                or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return order;
            }

            if (order.PaymentStatus != PaymentStatus.Unpaid)
            {
                throw new PaymentOperationException(409, $"Order is in payment state {order.PaymentStatus} and cannot be paid.");
            }

            PaymentMethod? savedPaymentMethod = null;
            PayPalCardSource cardSource;

            if (paymentMethodId.HasValue)
            {
                savedPaymentMethod = await _context.PaymentMethods
                    .FirstOrDefaultAsync(
                        pm => pm.Id == paymentMethodId.Value && pm.OwnerId == buyerId,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (savedPaymentMethod is null)
                {
                    throw new PaymentOperationException(404, "Saved payment method not found.");
                }

                if (string.IsNullOrWhiteSpace(savedPaymentMethod.CardId))
                {
                    throw new PaymentOperationException(409, "Saved payment method is no longer usable.");
                }

                cardSource = new PayPalCardSource
                {
                    VaultId = savedPaymentMethod.CardId,
                    StoredCredentialUsage = savedPaymentMethod.UsageCount == 0 ? "FIRST" : "SUBSEQUENT"
                };
            }
            else
            {
                var normalized = NormalizeCard(card!, requireFutureExpiry: true);
                cardSource = new PayPalCardSource
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = MapBillingAddress(normalized.BillingAddress, order.ShipToAddress.Country)
                };
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? EnsureCurrency() : order.Currency;
            var amount = order.Total();
            var invoiceId = string.IsNullOrWhiteSpace(order.InvoiceId) ? $"ESW-{order.Id}" : order.InvoiceId!;
            var customId = string.IsNullOrWhiteSpace(order.PaymentCustomId) ? $"eshop-order-{order.Id}" : order.PaymentCustomId!;
            var requestSuffix = RequestSuffix(invoiceId);

            PayPalAuthorizationResult result;
            try
            {
                var payPalOrderId = order.PayPalOrderId;
                if (string.IsNullOrWhiteSpace(payPalOrderId))
                {
                    PayPalOrderCreationResult created;
                    try
                    {
                        created = await _payPalClient.CreateOrderAsync(
                            new PayPalCreateOrderRequest
                            {
                                Amount = amount,
                                Currency = currency,
                                CustomId = customId,
                                InvoiceId = invoiceId,
                                Description = $"eShopOnWeb order {order.Id}"
                            },
                            createRequestId: $"c{order.Id}-{requestSuffix}",
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (PayPalApiException ex) when (CombinedErrorText(ex).Contains("DUPLICATE_INVOICE_ID", StringComparison.Ordinal))
                    {
                        invoiceId = $"ESW-{Guid.NewGuid():N}";
                        customId = $"eshop-{Guid.NewGuid():N}";
                        order.SetPaymentReference(invoiceId, customId);
                        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        requestSuffix = RequestSuffix(invoiceId);

                        created = await _payPalClient.CreateOrderAsync(
                            new PayPalCreateOrderRequest
                            {
                                Amount = amount,
                                Currency = currency,
                                CustomId = customId,
                                InvoiceId = invoiceId,
                                Description = $"eShopOnWeb order {order.Id}"
                            },
                            createRequestId: $"c{order.Id}-{requestSuffix}",
                            cancellationToken).ConfigureAwait(false);
                    }

                    if (created.RequiresPayerAction)
                    {
                        throw new PaymentOperationException(
                            409,
                            "PayPal requires the shopper to approve this payment in a browser (PAYER_ACTION_REQUIRED). This API does not support a browser approval round-trip.");
                    }

                    if (string.IsNullOrWhiteSpace(created.PayPalOrderId))
                    {
                        throw new PaymentOperationException(502, "PayPal did not return an order id.");
                    }

                    payPalOrderId = created.PayPalOrderId;
                    order.SetPayPalOrderId(payPalOrderId);
                    await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                result = await _payPalClient.AuthorizeOrderAsync(
                    payPalOrderId!,
                    cardSource,
                    amount,
                    currency,
                    authorizeRequestId: $"a{order.Id}-{requestSuffix}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException("PayPal payment authorization failed", ex);
            }

            if (result.RequiresPayerAction)
            {
                throw new PaymentOperationException(
                    409,
                    "PayPal requires the shopper to approve this payment in a browser (PAYER_ACTION_REQUIRED). This API does not support a browser approval round-trip.");
            }

            if (string.IsNullOrWhiteSpace(result.AuthorizationId))
            {
                throw new PaymentOperationException(502, "PayPal did not return an authorization id.");
            }

            if (string.Equals(result.AuthorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(result.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(result.AuthorizationStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    422,
                    $"PayPal did not authorize the payment (authorization status {result.AuthorizationStatus}).");
            }

            order.SetCurrency(currency);
            order.MarkAuthorized(
                result.PayPalOrderId,
                result.AuthorizationId,
                result.AuthorizationStatus,
                result.AuthorizationCreatedAt ?? DateTimeOffset.UtcNow,
                result.AuthorizationCreatedAt,
                result.AuthorizationExpiresAt,
                savedPaymentMethod?.Id,
                result.CardLast4 ?? savedPaymentMethod?.Last4,
                result.CardBrand ?? savedPaymentMethod?.Brand);

            savedPaymentMethod?.MarkUsed();

            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Authorized order {OrderId} for {Amount} {Currency}: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, status {AuthorizationStatus}",
                order.Id,
                amount,
                currency,
                result.PayPalOrderId,
                result.AuthorizationId,
                result.AuthorizationStatus);

            return order;
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.Status == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Voided)
            {
                throw new PaymentOperationException(409, "Cancelled orders cannot be fulfilled.");
            }

            if (order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return order;
            }

            if (order.PaymentStatus != PaymentStatus.Authorized ||
                string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                throw new PaymentOperationException(
                    409,
                    "Order is not authorized. The shopper must pay for the order before it can be fulfilled.");
            }

            if (string.Equals(order.PayPalAuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(order.PayPalAuthorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    409,
                    $"Authorization {order.PayPalAuthorizationId} has status {order.PayPalAuthorizationStatus} and cannot be captured. The operator must obtain a new payment authorization from the shopper before fulfilling this order.");
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? EnsureCurrency() : order.Currency;
            var amount = order.Total();
            var invoiceId = string.IsNullOrWhiteSpace(order.InvoiceId) ? $"ESW-{order.Id}" : order.InvoiceId!;
            var requestSuffix = RequestSuffix(invoiceId);
            var authorizationId = order.PayPalAuthorizationId!;
            var reauthorized = false;

            if (IsAuthorizationStale(order))
            {
                try
                {
                    authorizationId = await ReauthorizeOrderAsync(order, amount, currency, cancellationToken)
                        .ConfigureAwait(false);
                    reauthorized = true;
                }
                catch (PayPalApiException ex) when (IsReauthorizationTooSoon(ex))
                {
                }
                catch (PayPalApiException ex)
                {
                    throw new PaymentOperationException(
                        409,
                        $"Authorization {authorizationId} is stale and could not be renewed: {ex.ToOperatorMessage().TrimEnd('.')}. The operator must obtain a new payment authorization from the shopper before fulfilling this order.");
                }
            }

            try
            {
                var capture = await _payPalClient.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    currency,
                    invoiceId,
                    $"cap{order.Id}-{requestSuffix}",
                    cancellationToken).ConfigureAwait(false);

                return await CompleteCaptureAsync(order, capture, amount, currency, cancellationToken).ConfigureAwait(false);
            }
            catch (PayPalApiException ex) when (IsAuthorizationExpiredError(ex) && !reauthorized)
            {
                try
                {
                    authorizationId = await ReauthorizeOrderAsync(order, amount, currency, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (PayPalApiException reauthorizeEx)
                {
                    throw new PaymentOperationException(
                        409,
                        $"Authorization {authorizationId} has expired and could not be renewed: {reauthorizeEx.ToOperatorMessage().TrimEnd('.')}. The operator must obtain a new payment authorization from the shopper before fulfilling this order.");
                }

                try
                {
                    var capture = await _payPalClient.CaptureAuthorizationAsync(
                        authorizationId,
                        amount,
                        currency,
                        invoiceId,
                        $"cap{order.Id}-{requestSuffix}",
                        cancellationToken).ConfigureAwait(false);

                    return await CompleteCaptureAsync(order, capture, amount, currency, cancellationToken).ConfigureAwait(false);
                }
                catch (PayPalApiException retryEx)
                {
                    throw new PaymentOperationException(
                        409,
                        $"Authorization {authorizationId} was renewed but PayPal capture failed: {retryEx.ToOperatorMessage().TrimEnd('.')}. The operator must resolve the payment issue before fulfilling this order.");
                }
            }
            catch (PayPalApiException ex) when (IsVoidedError(ex))
            {
                throw new PaymentOperationException(
                    409,
                    $"Authorization {authorizationId} is no longer capturable: {ex.ToOperatorMessage().TrimEnd('.')}. The operator must obtain a new payment authorization from the shopper before fulfilling this order.");
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException("PayPal payment capture failed", ex);
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.Status == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Voided)
            {
                return order;
            }

            if (order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded ||
                order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                throw new PaymentOperationException(
                    409,
                    "Fulfilled or captured orders cannot be cancelled. Issue a refund instead.");
            }

            if (order.PaymentStatus == PaymentStatus.Unpaid ||
                string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                order.MarkCancelled();
                await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Cancelled unpaid order {OrderId}", order.Id);
                return order;
            }

            try
            {
                await _payPalClient.VoidAuthorizationAsync(
                    order.PayPalAuthorizationId!,
                    $"v{order.Id}-{RequestSuffix(order.InvoiceId ?? $"ESW-{order.Id}")}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PayPalApiException ex) when (IsVoidedError(ex))
            {
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException("PayPal payment cancellation failed", ex);
            }

            order.MarkVoided();
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Voided authorization {AuthorizationId} for order {OrderId}",
                order.PayPalAuthorizationId,
                order.Id);

            return order;
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<(Order Order, PaymentRefund Refund)> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? noteToPayer,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        var key = NormalizeIdempotencyKey(idempotencyKey);

        var semaphore = GetOrderLock(orderId);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            var existing = order.Refunds.FirstOrDefault(r =>
                string.Equals(r.IdempotencyKey, key, StringComparison.Ordinal));
            if (existing is not null)
            {
                return (order, existing);
            }

            if (order.PaymentStatus is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded) ||
                string.IsNullOrWhiteSpace(order.PayPalCaptureId))
            {
                throw new PaymentOperationException(
                    409,
                    "Refunds are only available after the order has been fulfilled and the payment captured.");
            }

            var captured = order.CapturedAmount ?? order.Total();
            if (captured <= 0)
            {
                throw new PaymentOperationException(409, "The order has no captured payment to refund.");
            }

            var remaining = captured - order.RefundedAmount;
            if (remaining <= 0)
            {
                throw new PaymentOperationException(409, "The order has already been fully refunded.");
            }

            decimal? requestedAmount = amount.HasValue
                ? Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero)
                : null;

            if (requestedAmount.HasValue && requestedAmount.Value <= 0)
            {
                throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
            }

            if (requestedAmount.HasValue && requestedAmount.Value > remaining)
            {
                throw new PaymentOperationException(
                    409,
                    $"Refund amount {requestedAmount.Value:0.00} exceeds the remaining refundable amount {remaining:0.00}.");
            }

            var localAmount = requestedAmount ?? remaining;
            var currency = string.IsNullOrWhiteSpace(order.Currency) ? EnsureCurrency() : order.Currency;
            var invoiceId = string.IsNullOrWhiteSpace(order.InvoiceId) ? $"ESW-{order.Id}" : order.InvoiceId!;
            var customId = string.IsNullOrWhiteSpace(order.PaymentCustomId) ? $"eshop-order-{order.Id}" : order.PaymentCustomId!;
            var requestId = BuildRefundRequestId(order, key);

            PayPalRefundResult result;
            try
            {
                result = await _payPalClient.RefundCaptureAsync(
                    order.PayPalCaptureId!,
                    requestedAmount,
                    currency,
                    invoiceId,
                    customId,
                    noteToPayer,
                    requestId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException("PayPal refund failed", ex);
            }

            var actualAmount = Math.Round(result.Amount > 0 ? result.Amount : localAmount, 2, MidpointRounding.AwayFromZero);
            if (actualAmount > remaining)
            {
                actualAmount = remaining;
            }

            var refund = order.AddRefund(
                result.RefundId,
                actualAmount,
                string.IsNullOrWhiteSpace(result.Currency) ? currency : result.Currency,
                result.Status,
                key,
                result.CreatedAt ?? DateTimeOffset.UtcNow,
                noteToPayer);

            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Refunded {Amount} {Currency} for order {OrderId}: PayPal refund {RefundId}, status {RefundStatus}, total refunded {RefundedAmount}",
                actualAmount,
                refund.Currency,
                order.Id,
                refund.PayPalRefundId,
                refund.Status,
                order.RefundedAmount);

            return (order, refund);
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<IReadOnlyList<Order>> GetOrdersByBuyerAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            return Array.Empty<Order>();
        }

        return await _context.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string ownerId,
        CardDetailsInput card,
        string? alias,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        var normalized = NormalizeCard(card, requireFutureExpiry: true);
        var merchantCustomerId = BuildMerchantCustomerId(ownerId);

        PayPalVaultResult result;
        try
        {
            result = await _payPalClient.CreatePaymentTokenAsync(
                new PayPalVaultCardRequest
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = MapBillingAddress(normalized.BillingAddress, "US")
                },
                merchantCustomerId,
                $"pm-{Guid.NewGuid():N}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("PayPal could not save the card", ex);
        }

        if (result.RequiresPayerAction)
        {
            throw new PaymentOperationException(
                409,
                "PayPal requires the shopper to approve saving this card in a browser (PAYER_ACTION_REQUIRED). This API does not support a browser approval round-trip.");
        }

        if (string.IsNullOrWhiteSpace(result.TokenId))
        {
            throw new PaymentOperationException(502, "PayPal did not return a saved-card token id.");
        }

        var last4 = result.Last4;
        if (string.IsNullOrWhiteSpace(last4))
        {
            last4 = normalized.Number[^4..];
        }

        var paymentMethod = new PaymentMethod(
            ownerId,
            result.TokenId,
            last4!,
            result.Brand,
            string.IsNullOrWhiteSpace(result.Expiry) ? normalized.Expiry : result.Expiry,
            string.IsNullOrWhiteSpace(result.CardholderName) ? normalized.Name : result.CardholderName,
            string.IsNullOrWhiteSpace(alias) ? null : alias.Trim());

        _context.PaymentMethods.Add(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Saved payment method {PaymentMethodId} for buyer {BuyerId}: {Brand} ending {Last4}",
            paymentMethod.Id,
            ownerId,
            paymentMethod.Brand,
            paymentMethod.Last4);

        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return Array.Empty<PaymentMethod>();
        }

        return await _context.PaymentMethods
            .AsNoTracking()
            .Where(pm => pm.OwnerId == ownerId)
            .OrderByDescending(pm => pm.CreatedAt)
            .ThenByDescending(pm => pm.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeletePaymentMethodAsync(
        string ownerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(
                pm => pm.Id == paymentMethodId && pm.OwnerId == ownerId,
                cancellationToken)
            .ConfigureAwait(false);

        if (paymentMethod is null)
        {
            throw new PaymentOperationException(404, "Saved payment method not found.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPalClient.DeletePaymentTokenAsync(paymentMethod.CardId!, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (PayPalApiException ex) when (ex.StatusCode == 404)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "PayPal token deletion failed for saved payment method {PaymentMethodId}: {Error}",
                    paymentMethod.Id,
                    ex.Message);
            }
        }

        _context.PaymentMethods.Remove(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Deleted saved payment method {PaymentMethodId} for buyer {BuyerId}",
            paymentMethodId,
            ownerId);
    }

    public async Task<ReconciliationResult> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentOperationException(400, "The reconciliation 'from' date-time must not be after 'to'.");
        }

        var startUtc = from.ToUniversalTime();
        var endUtc = to.ToUniversalTime();
        var transactions = new List<PayPalTransaction>();
        var seenTransactions = new HashSet<string>(StringComparer.Ordinal);

        if (startUtc == endUtc)
        {
            await FetchTransactionRangeAsync(startUtc, endUtc, transactions, seenTransactions, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var cursor = startUtc;
            while (cursor < endUtc)
            {
                var chunkEnd = cursor.AddDays(30);
                if (chunkEnd > endUtc)
                {
                    chunkEnd = endUtc;
                }

                await FetchTransactionRangeAsync(cursor, chunkEnd, transactions, seenTransactions, cancellationToken)
                    .ConfigureAwait(false);
                cursor = chunkEnd;
            }
        }

        var allOrders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.Refunds)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        bool InRange(DateTimeOffset? value)
        {
            if (!value.HasValue)
            {
                return false;
            }

            var utc = value.Value.ToUniversalTime();
            return utc >= startUtc && utc <= endUtc;
        }

        var relevantOrders = allOrders.Where(o =>
                InRange(o.OrderDate) ||
                InRange(o.PaymentAuthorizedAt) ||
                InRange(o.PaymentCapturedAt) ||
                o.Refunds.Any(r => InRange(r.CreatedAt)))
            .ToList();

        var invoiceLookup = new Dictionary<string, Order>(StringComparer.Ordinal);
        var customLookup = new Dictionary<string, Order>(StringComparer.Ordinal);
        foreach (var order in allOrders)
        {
            invoiceLookup[!string.IsNullOrWhiteSpace(order.InvoiceId) ? order.InvoiceId! : $"ESW-{order.Id}"] = order;
            customLookup[!string.IsNullOrWhiteSpace(order.PaymentCustomId) ? order.PaymentCustomId! : $"eshop-order-{order.Id}"] = order;
        }

        var paypalIdLookup = new Dictionary<string, Order>(StringComparer.Ordinal);
        foreach (var order in allOrders)
        {
            foreach (var id in OrderPayPalIds(order))
            {
                paypalIdLookup[id] = order;
            }
        }

        var matched = new List<ReconciliationMatch>();
        var matchedOrderIds = new HashSet<int>();
        var unmatchedTransactions = new List<PayPalTransaction>();

        foreach (var transaction in transactions)
        {
            Order? matchedOrder = null;
            var reason = string.Empty;

            if (!string.IsNullOrWhiteSpace(transaction.InvoiceId) &&
                invoiceLookup.TryGetValue(transaction.InvoiceId!, out var byInvoice))
            {
                matchedOrder = byInvoice;
                reason = "invoice_id";
            }
            else if (!string.IsNullOrWhiteSpace(transaction.CustomId) &&
                     customLookup.TryGetValue(transaction.CustomId!, out var byCustom))
            {
                matchedOrder = byCustom;
                reason = "custom_id";
            }
            else if (!string.IsNullOrWhiteSpace(transaction.PayPalReferenceId) &&
                     paypalIdLookup.TryGetValue(transaction.PayPalReferenceId!, out var byReference))
            {
                matchedOrder = byReference;
                reason = "paypal_reference_id";
            }
            else if (!string.IsNullOrWhiteSpace(transaction.TransactionId) &&
                     paypalIdLookup.TryGetValue(transaction.TransactionId!, out var byTransaction))
            {
                matchedOrder = byTransaction;
                reason = "transaction_id";
            }

            if (matchedOrder is null)
            {
                unmatchedTransactions.Add(transaction);
                continue;
            }

            matchedOrderIds.Add(matchedOrder.Id);
            matched.Add(new ReconciliationMatch
            {
                OrderId = matchedOrder.Id,
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                MatchReason = reason
            });
        }

        var unmatchedOrders = relevantOrders
            .Where(o => !matchedOrderIds.Contains(o.Id))
            .Where(o => o.PaymentStatus != PaymentStatus.Unpaid ||
                        !string.IsNullOrWhiteSpace(o.PayPalOrderId) ||
                        !string.IsNullOrWhiteSpace(o.PayPalAuthorizationId) ||
                        !string.IsNullOrWhiteSpace(o.PayPalCaptureId) ||
                        o.Refunds.Count > 0)
            .Select(MapReconciliationOrder)
            .ToList();

        return new ReconciliationResult
        {
            From = from,
            To = to,
            PayPalTransactions = transactions.Select(MapReconciliationTransaction).ToList(),
            EshopOrders = relevantOrders.Select(MapReconciliationOrder).ToList(),
            Matched = matched,
            UnmatchedPayPalTransactions = unmatchedTransactions.Select(MapReconciliationTransaction).ToList(),
            UnmatchedOrders = unmatchedOrders
        };
    }

    private async Task FetchTransactionRangeAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        List<PayPalTransaction> transactions,
        HashSet<string> seenTransactions,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var zeroBased = false;
        PayPalTransactionSearchPage first;
        try
        {
            first = await _payPalClient.SearchTransactionsAsync(start, end, 1, pageSize, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("PayPal transaction search failed", ex);
        }

        if (first.Transactions.Count == 0 && first.TotalItems > 0)
        {
            zeroBased = true;
            try
            {
                first = await _payPalClient.SearchTransactionsAsync(start, end, 0, pageSize, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException("PayPal transaction search failed", ex);
            }
        }

        AddTransactions(first.Transactions, transactions, seenTransactions);

        var totalPages = first.TotalPages;
        if (totalPages <= 0 && first.TotalItems > 0)
        {
            totalPages = (int)Math.Ceiling(first.TotalItems / (double)pageSize);
        }

        if (zeroBased)
        {
            for (var page = 1; page < totalPages; page++)
            {
                PayPalTransactionSearchPage next;
                try
                {
                    next = await _payPalClient.SearchTransactionsAsync(start, end, page, pageSize, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException("PayPal transaction search failed", ex);
                }

                if (next.Transactions.Count == 0)
                {
                    break;
                }

                AddTransactions(next.Transactions, transactions, seenTransactions);
            }
        }
        else
        {
            for (var page = 2; page <= totalPages; page++)
            {
                PayPalTransactionSearchPage next;
                try
                {
                    next = await _payPalClient.SearchTransactionsAsync(start, end, page, pageSize, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException("PayPal transaction search failed", ex);
                }

                if (next.Transactions.Count == 0)
                {
                    break;
                }

                AddTransactions(next.Transactions, transactions, seenTransactions);
            }
        }
    }

    private static void AddTransactions(
        IReadOnlyList<PayPalTransaction> source,
        List<PayPalTransaction> destination,
        HashSet<string> seen)
    {
        foreach (var transaction in source)
        {
            var key = TransactionKey(transaction);
            if (seen.Add(key))
            {
                destination.Add(transaction);
            }
        }
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> ReauthorizeOrderAsync(
        Order order,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        var reauthorized = await _payPalClient.ReauthorizeAuthorizationAsync(
            order.PayPalAuthorizationId!,
            amount,
            currency,
            $"ra{order.Id}-{RequestSuffix(order.InvoiceId ?? $"ESW-{order.Id}")}",
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(reauthorized.AuthorizationId))
        {
            throw new PayPalApiException(502, "REAUTHORIZE_FAILED", "PayPal returned no authorization id.");
        }

        order.UpdateAuthorization(
            reauthorized.AuthorizationId,
            reauthorized.AuthorizationStatus,
            reauthorized.AuthorizationCreatedAt ?? DateTimeOffset.UtcNow,
            reauthorized.AuthorizationCreatedAt,
            reauthorized.AuthorizationExpiresAt);

        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "Renewed authorization for order {OrderId}: new authorization {AuthorizationId}, status {AuthorizationStatus}",
            order.Id,
            reauthorized.AuthorizationId,
            reauthorized.AuthorizationStatus);

        return reauthorized.AuthorizationId;
    }

    private async Task<Order> CompleteCaptureAsync(
        Order order,
        PayPalCaptureResult capture,
        decimal requestedAmount,
        string currency,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(capture.CaptureId))
        {
            throw new PaymentOperationException(502, "PayPal did not return a capture id.");
        }

        if (string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                409,
                $"PayPal capture failed with status {capture.Status}. The operator must resolve the payment issue before fulfilling this order.");
        }

        var capturedAmount = capture.Amount > 0 ? capture.Amount : requestedAmount;
        order.MarkCaptured(
            capture.CaptureId,
            capture.Status,
            capturedAmount,
            string.IsNullOrWhiteSpace(capture.Currency) ? currency : capture.Currency,
            capture.PayPalFee,
            capture.NetAmount,
            capture.CreatedAt ?? DateTimeOffset.UtcNow);

        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Captured order {OrderId}: capture {CaptureId}, status {CaptureStatus}, amount {CapturedAmount}, fee {PayPalFee}, net {NetAmount}",
            order.Id,
            capture.CaptureId,
            capture.Status,
            capturedAmount,
            capture.PayPalFee,
            capture.NetAmount);

        return order;
    }

    private static bool IsAuthorizationStale(Order order)
    {
        var now = DateTimeOffset.UtcNow;
        if (order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= now)
        {
            return true;
        }

        if (order.AuthorizationCreatedAt.HasValue && order.AuthorizationCreatedAt.Value.AddDays(3) <= now)
        {
            return true;
        }

        return false;
    }

    private static bool IsReauthorizationTooSoon(PayPalApiException ex)
    {
        var text = CombinedErrorText(ex);
        return text.Contains("REAUTHORIZATION_TOO_SOON", StringComparison.Ordinal) ||
               text.Contains("TOO_SOON", StringComparison.Ordinal) ||
               text.Contains("DAY 4 TO DAY 29", StringComparison.Ordinal);
    }

    private static bool IsAuthorizationExpiredError(PayPalApiException ex)
    {
        var text = CombinedErrorText(ex);
        return text.Contains("EXPIRED", StringComparison.Ordinal) ||
               text.Contains("AUTHORIZATION_EXPIRED", StringComparison.Ordinal);
    }

    private static bool IsVoidedError(PayPalApiException ex)
    {
        var text = CombinedErrorText(ex);
        return text.Contains("VOIDED", StringComparison.Ordinal) ||
               text.Contains("ALREADY_VOIDED", StringComparison.Ordinal);
    }

    private static string CombinedErrorText(PayPalApiException ex)
    {
        return $"{ex.Name} {ex.Message} {string.Join(" ", ex.Issues)}".ToUpperInvariant();
    }

    private static PaymentOperationException MapPayPalException(string operation, PayPalApiException ex)
    {
        var text = CombinedErrorText(ex);
        if (text.Contains("PAYER_ACTION_REQUIRED", StringComparison.Ordinal) ||
            text.Contains("PAYER_ACTION", StringComparison.Ordinal))
        {
            return new PaymentOperationException(
                409,
                "PayPal requires the shopper to approve the payment in a browser (PAYER_ACTION_REQUIRED). This API does not support a browser approval round-trip.");
        }

        var statusCode = ex.StatusCode switch
        {
            409 => 409,
            400 or 422 => 422,
            404 => 409,
            401 or 403 => 502,
            _ => 502
        };

        var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" (PayPal debug id {ex.DebugId})";
        return new PaymentOperationException(statusCode, $"{operation}: {ex.ToOperatorMessage()}{debug}");
    }

    private static CardDetailsInput NormalizeCard(CardDetailsInput card, bool requireFutureExpiry)
    {
        if (card is null)
        {
            throw new PaymentOperationException(400, "Card details are required.");
        }

        var name = card.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(400, "Cardholder name is required.");
        }

        var number = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19)
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry, requireFutureExpiry);
        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (securityCode.Length is < 3 or > 4 || !securityCode.All(char.IsDigit))
        {
            throw new PaymentOperationException(400, "Card security code must be 3 or 4 digits.");
        }

        CardAddressInput? address = null;
        if (card.BillingAddress is not null)
        {
            address = new CardAddressInput
            {
                AddressLine1 = card.BillingAddress.AddressLine1?.Trim(),
                AddressLine2 = card.BillingAddress.AddressLine2?.Trim(),
                City = card.BillingAddress.City?.Trim(),
                State = card.BillingAddress.State?.Trim(),
                PostalCode = card.BillingAddress.PostalCode?.Trim(),
                CountryCode = card.BillingAddress.CountryCode?.Trim()
            };
        }

        return new CardDetailsInput
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = address
        };
    }

    private static string NormalizeExpiry(string? rawExpiry, bool requireFutureExpiry)
    {
        var expiry = (rawExpiry ?? string.Empty).Trim();
        int year;
        int month;

        if (Regex.IsMatch(expiry, @"^\d{4}-\d{2}$"))
        {
            year = int.Parse(expiry[..4], CultureInfo.InvariantCulture);
            month = int.Parse(expiry[5..7], CultureInfo.InvariantCulture);
        }
        else if (Regex.IsMatch(expiry, @"^\d{1,2}/\d{2}(\d{2})?$"))
        {
            var parts = expiry.Split('/');
            month = int.Parse(parts[0], CultureInfo.InvariantCulture);
            year = parts[1].Length == 2
                ? 2000 + int.Parse(parts[1], CultureInfo.InvariantCulture)
                : int.Parse(parts[1], CultureInfo.InvariantCulture);
        }
        else
        {
            throw new PaymentOperationException(400, "Card expiry must be in YYYY-MM format.");
        }

        if (month is < 1 or > 12)
        {
            throw new PaymentOperationException(400, "Card expiry month is invalid.");
        }

        if (requireFutureExpiry)
        {
            var now = DateTimeOffset.UtcNow;
            if (year < now.Year || (year == now.Year && month < now.Month))
            {
                throw new PaymentOperationException(400, "Card expiry must be in the future.");
            }
        }

        return $"{year:0000}-{month:00}";
    }

    private static PayPalAddress? MapBillingAddress(CardAddressInput? input, string? fallbackCountry)
    {
        if (input is null)
        {
            return null;
        }

        var country = !string.IsNullOrWhiteSpace(input.CountryCode)
            ? input.CountryCode!.Trim().ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(fallbackCountry) ? fallbackCountry.Trim().ToUpperInvariant() : "US");

        return new PayPalAddress
        {
            AddressLine1 = input.AddressLine1,
            AddressLine2 = input.AddressLine2,
            City = input.City,
            State = input.State,
            PostalCode = input.PostalCode,
            CountryCode = country
        };
    }

    private static string BuildMerchantCustomerId(string ownerId)
    {
        return $"eshop-{HashHex(ownerId)[..32]}";
    }

    private static string NormalizeIdempotencyKey(string idempotencyKey)
    {
        var key = (idempotencyKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new PaymentOperationException(400, "An idempotency key is required for refunds.");
        }

        return key.Length <= 200 ? key : $"sha256:{HashHex(key)}";
    }

    private static string BuildRefundRequestId(Order order, string idempotencyKey)
    {
        var suffix = RequestSuffix(string.IsNullOrWhiteSpace(order.InvoiceId) ? $"ESW-{order.Id}" : order.InvoiceId!);
        var hash = HashHex(idempotencyKey);
        return $"r{order.Id}-{suffix}-{hash[..10]}";
    }

    private static string RequestSuffix(string invoiceId)
    {
        return HashHex(invoiceId)[..12];
    }

    private static string HashHex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private string EnsureCurrency()
    {
        if (string.IsNullOrWhiteSpace(_options.Currency))
        {
            throw new PaymentOperationException(500, "PayPal currency is not configured (PayPal:Currency).");
        }

        return _options.Currency.Trim().ToUpperInvariant();
    }

    private static SemaphoreSlim GetOrderLock(int orderId)
    {
        return OrderLocks.GetOrAdd($"order-{orderId}", _ => new SemaphoreSlim(1, 1));
    }

    private static IEnumerable<string> OrderPayPalIds(Order order)
    {
        if (!string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            yield return order.PayPalOrderId!;
        }

        if (!string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            yield return order.PayPalAuthorizationId!;
        }

        if (!string.IsNullOrWhiteSpace(order.PayPalCaptureId))
        {
            yield return order.PayPalCaptureId!;
        }

        foreach (var refund in order.Refunds)
        {
            if (!string.IsNullOrWhiteSpace(refund.PayPalRefundId))
            {
                yield return refund.PayPalRefundId;
            }
        }
    }

    private static string TransactionKey(PayPalTransaction transaction)
    {
        return $"{transaction.TransactionId}|{transaction.EventCode}|{transaction.InitiationDate:o}|{transaction.Amount}|{transaction.Status}";
    }

    private static ReconciliationTransaction MapReconciliationTransaction(PayPalTransaction transaction)
    {
        return new ReconciliationTransaction
        {
            TransactionId = transaction.TransactionId,
            PayPalReferenceId = transaction.PayPalReferenceId,
            ReferenceIdType = transaction.ReferenceIdType,
            EventCode = transaction.EventCode,
            Status = transaction.Status,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            FeeAmount = transaction.FeeAmount,
            FeeCurrency = transaction.FeeCurrency,
            InitiationDate = transaction.InitiationDate,
            UpdatedDate = transaction.UpdatedDate,
            InvoiceId = transaction.InvoiceId,
            CustomId = transaction.CustomId,
            InstrumentType = transaction.InstrumentType,
            InstrumentSubType = transaction.InstrumentSubType
        };
    }

    private static ReconciliationOrder MapReconciliationOrder(Order order)
    {
        return new ReconciliationOrder
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderStatus = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = order.Currency,
            OrderDate = order.OrderDate,
            PayPalOrderId = order.PayPalOrderId,
            PayPalAuthorizationId = order.PayPalAuthorizationId,
            PayPalCaptureId = order.PayPalCaptureId,
            CapturedAmount = order.CapturedAmount,
            RefundedAmount = order.RefundedAmount,
            PayPalRefundIds = order.Refunds.Select(r => r.PayPalRefundId).ToList()
        };
    }
}
