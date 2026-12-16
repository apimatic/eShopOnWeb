using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments.PayPal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> PaymentMethodLocks = new();

    private readonly CatalogContext _db;
    private readonly IPayPalClient _paypal;
    private readonly PayPalOptions _options;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext db,
        IPayPalClient paypal,
        IOptions<PayPalOptions> options,
        IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _options = options.Value;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    private static SemaphoreSlim OrderLock(int orderId) =>
        OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));

    private static SemaphoreSlim PaymentMethodLock(int paymentMethodId) =>
        PaymentMethodLocks.GetOrAdd(paymentMethodId, _ => new SemaphoreSlim(1, 1));

    private string ConfiguredCurrency
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_options.Currency))
            {
                throw new InvalidOperationException(
                    "PayPal currency is not configured. Provide PayPal:Currency via configuration or the PAYPAL_CURRENCY environment variable.");
            }

            return _options.Currency!.Trim().ToUpperInvariant();
        }
    }

    private Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    public async Task<Order> CreateOrderAsync(
        string buyerId,
        Address shippingAddress,
        IReadOnlyList<OrderItemRequest> items,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        if (items == null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one order item is required.");
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "Every order item quantity must be greater than zero.");
        }

        if (items.Any(i => i.CatalogItemId <= 0))
        {
            throw new PaymentOperationException(400, "Every order item must reference a valid catalog item id.");
        }

        var requestedQuantities = items
            .GroupBy(i => i.CatalogItemId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

        var catalogItemIds = requestedQuantities.Keys.ToList();
        var catalogItems = await _db.CatalogItems
            .Where(ci => catalogItemIds.Contains(ci.Id))
            .ToListAsync(cancellationToken);

        var missingIds = catalogItemIds.Where(id => catalogItems.All(ci => ci.Id != id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentOperationException(
                400,
                $"Catalog item(s) not found: {string.Join(", ", missingIds)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var catalogItem in catalogItems)
        {
            var quantity = requestedQuantities[catalogItem.Id];
            var itemOrdered = new CatalogItemOrdered(
                catalogItem.Id,
                catalogItem.Name,
                _uriComposer.ComposePicUri(catalogItem.PictureUri));
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, quantity));
        }

        var order = new Order(buyerId, shippingAddress, orderItems);
        order.SetPaymentCurrency(ConfiguredCurrency);
        order.SetInvoiceId($"ESHOP-{Guid.NewGuid():N}");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created order {OrderId} for shopper {BuyerId} with total {Total} {Currency}",
            order.Id,
            buyerId,
            order.Total(),
            order.Currency);

        return order;
    }

    public async Task<Order> PayOrderAsync(
        int orderId,
        string buyerId,
        PayOrderCommand command,
        CancellationToken cancellationToken = default)
    {
        var gate = OrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.Status == OrderStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "The order has been cancelled and cannot be paid.");
            }

            if (order.PaymentStatus is PaymentStatuses.Authorized
                or PaymentStatuses.Captured
                or PaymentStatuses.PartiallyRefunded
                or PaymentStatuses.Refunded)
            {
                return order;
            }

            if (order.Status != OrderStatuses.AwaitingPayment && order.Status != OrderStatuses.Authorized)
            {
                throw new PaymentOperationException(409, $"Order {order.Id} cannot be paid in status {order.Status}.");
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? ConfiguredCurrency : order.Currency!;
            if (string.IsNullOrWhiteSpace(order.Currency))
            {
                order.SetPaymentCurrency(currency);
            }

            var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
            if (total <= 0)
            {
                throw new PaymentOperationException(400, "The order total must be greater than zero.");
            }

            PayPalCardRequest cardRequest;
            int? savedPaymentMethodId = null;

            if (command.PaymentMethodId.HasValue)
            {
                var saved = await _db.PaymentMethods
                    .FirstOrDefaultAsync(
                        pm => pm.Id == command.PaymentMethodId.Value &&
                              pm.OwnerId == buyerId,
                        cancellationToken);
                if (saved == null || string.IsNullOrWhiteSpace(saved.CardId))
                {
                    throw new PaymentOperationException(404, "Saved payment method not found.");
                }

                savedPaymentMethodId = saved.Id;
                cardRequest = new PayPalCardRequest
                {
                    VaultId = saved.CardId,
                    StoredCredential = new PayPalStoredCredential
                    {
                        PaymentInitiator = "CUSTOMER",
                        PaymentType = "ONE_TIME",
                        Usage = "SUBSEQUENT"
                    }
                };
            }
            else if (command.Card != null)
            {
                var card = NormalizeCard(command.Card);
                cardRequest = new PayPalCardRequest
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = BuildBillingAddress(card.BillingAddress, order.ShipToAddress)
                };
            }
            else
            {
                throw new PaymentOperationException(
                    400,
                    "Provide either card details for a one-off payment or a saved paymentMethodId.");
            }

            var payPalOrderId = order.PayPalOrderId;
            if (string.IsNullOrWhiteSpace(payPalOrderId))
            {
                var createRequest = new PayPalCreateOrderRequest
                {
                    Intent = "AUTHORIZE",
                    PurchaseUnits = new List<PayPalPurchaseUnitRequest>
                    {
                        new()
                        {
                            ReferenceId = order.Id.ToString(CultureInfo.InvariantCulture),
                            CustomId = order.Id.ToString(CultureInfo.InvariantCulture),
                            InvoiceId = order.InvoiceId,
                            Description = $"eShop order {order.Id}",
                            Amount = BuildMoney(currency, total)
                        }
                    }
                };

                try
                {
                    var created = await _paypal.CreateOrderAsync(
                        createRequest,
                        $"esh-create-{order.InvoiceId}",
                        cancellationToken);

                    if (created == null || string.IsNullOrWhiteSpace(created.Id))
                    {
                        throw new PaymentOperationException(502, "PayPal did not return an order id.");
                    }

                    payPalOrderId = created.Id;
                    order.RecordPayPalOrderId(payPalOrderId);
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, "PayPal order creation");
                }
            }

            PayPalAuthorization? authorization = null;
            PayPalOrderResponse? authorizeResponse = null;
            try
            {
                authorizeResponse = await _paypal.AuthorizeOrderAsync(
                    payPalOrderId!,
                    new PayPalOrderAuthorizeRequest
                    {
                        PaymentSource = new PayPalPaymentSource { Card = cardRequest }
                    },
                    $"esh-auth-{order.Id}-{Guid.NewGuid():N}",
                    cancellationToken);

                authorization = ExtractAuthorization(authorizeResponse);
            }
            catch (PayPalApiException ex) when (
                ex.HasIssueContaining("ORDER_ALREADY_AUTHORIZED") ||
                ex.Message.Contains("already authorized", StringComparison.OrdinalIgnoreCase))
            {
                var existing = await _paypal.GetOrderAsync(payPalOrderId!, cancellationToken);
                authorizeResponse = existing;
                authorization = ExtractAuthorization(existing);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, "PayPal authorization");
            }

            if (authorization == null && authorizeResponse != null)
            {
                try
                {
                    var existing = await _paypal.GetOrderAsync(payPalOrderId!, cancellationToken);
                    authorizeResponse = existing;
                    authorization = ExtractAuthorization(existing);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, "PayPal order lookup");
                }
            }

            if (authorizeResponse?.Status == "PAYER_ACTION_REQUIRED")
            {
                throw new PaymentOperationException(
                    409,
                    "PayPal requires payer approval (browser/3-D Secure challenge) for this card. Interactive approval is not supported; use a card that completes without a challenge.",
                    "PAYER_ACTION_REQUIRED");
            }

            if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                throw new PaymentOperationException(
                    502,
                    $"PayPal did not return an authorization for order {order.Id} (status: {authorizeResponse?.Status ?? "unknown"}).");
            }

            ValidateAuthorizationAmount(authorization, currency, total, order.Id);

            var expiresAt = ParsePayPalDate(authorization.ExpirationTime);
            order.MarkAuthorized(
                authorizeResponse?.Id ?? payPalOrderId!,
                authorization.Id,
                authorization.Status ?? "CREATED",
                expiresAt,
                savedPaymentMethodId);

            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Order {OrderId} authorized by PayPal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount} {Currency}",
                order.Id,
                order.PayPalOrderId,
                order.AuthorizationId,
                total,
                currency);

            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = OrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order == null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.Status == OrderStatuses.Fulfilled ||
                order.PaymentStatus is PaymentStatuses.Captured
                    or PaymentStatuses.PartiallyRefunded
                    or PaymentStatuses.Refunded)
            {
                return order;
            }

            if (order.Status == OrderStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "The order has been cancelled and cannot be fulfilled.");
            }

            if (string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                throw new PaymentOperationException(
                    409,
                    $"Order {order.Id} has not been paid/authorized yet; the shopper must authorize payment before fulfilment.");
            }

            if (order.AuthorizationStatus is "VOIDED" or "DENIED")
            {
                throw new PaymentOperationException(
                    409,
                    $"Order {order.Id} has authorization status {order.AuthorizationStatus} and cannot be captured. Operator action: cancel the order and have the shopper pay again.",
                    "AUTHORIZATION_NOT_CAPTURABLE");
            }

            if (order.AuthorizationExpiresAt.HasValue &&
                order.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow.AddMinutes(1))
            {
                await RenewAuthorizationAsync(order, cancellationToken);
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? ConfiguredCurrency : order.Currency!;
            var captureRequest = new PayPalCaptureRequest
            {
                FinalCapture = true,
                InvoiceId = order.InvoiceId,
                Amount = BuildMoney(currency, decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero))
            };

            PayPalCapture capture;
            try
            {
                capture = await _paypal.CaptureAuthorizationAsync(
                    order.AuthorizationId!,
                    captureRequest,
                    $"esh-capture-{order.Id}-{order.AuthorizationId}",
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex))
            {
                await RenewAuthorizationAsync(order, cancellationToken);

                try
                {
                    capture = await _paypal.CaptureAuthorizationAsync(
                        order.AuthorizationId!,
                        captureRequest,
                        $"esh-capture-{order.Id}-{order.AuthorizationId}-retry",
                        cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    throw MapCaptureException(retryEx, order);
                }
            }
            catch (PayPalApiException ex)
            {
                throw MapCaptureException(ex, order);
            }

            if (capture == null || string.IsNullOrWhiteSpace(capture.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a capture for the authorized payment.");
            }

            if (capture.Status is "FAILED" or "DECLINED")
            {
                throw new PaymentOperationException(
                    409,
                    $"PayPal capture {capture.Id} for order {order.Id} ended with status {capture.Status}. Operator action: retry or cancel the order.",
                    "CAPTURE_FAILED");
            }

            var capturedAmount = ParseMoney(capture.SellerReceivableBreakdown?.GrossAmount)
                                 ?? ParseMoney(capture.Amount)
                                 ?? decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
            var payPalFee = ParseMoney(capture.SellerReceivableBreakdown?.PayPalFee);
            var netAmount = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount);

            order.MarkFulfilled(
                capture.Id,
                capture.Status ?? "COMPLETED",
                capturedAmount,
                payPalFee,
                netAmount,
                DateTimeOffset.UtcNow);

            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Order {OrderId} fulfilled; capture {CaptureId}, captured {Captured}, fee {Fee}, net {Net}",
                order.Id,
                order.CaptureId,
                order.CapturedAmount,
                order.PayPalFee,
                order.NetAmount);

            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = OrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order == null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.Status == OrderStatuses.Cancelled)
            {
                return order;
            }

            if (order.Status == OrderStatuses.Fulfilled ||
                !string.IsNullOrWhiteSpace(order.CaptureId) ||
                order.PaymentStatus is PaymentStatuses.Captured
                    or PaymentStatuses.PartiallyRefunded
                    or PaymentStatuses.Refunded)
            {
                throw new PaymentOperationException(
                    409,
                    $"Order {order.Id} has already been fulfilled/captured and cannot be cancelled; use the refunds endpoint instead.",
                    "ALREADY_CAPTURED");
            }

            if (!string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                try
                {
                    var voided = await _paypal.VoidAuthorizationAsync(
                        order.AuthorizationId,
                        $"esh-void-{order.Id}-{order.AuthorizationId}",
                        cancellationToken);

                    if (!string.IsNullOrWhiteSpace(voided?.Status))
                    {
                        order.UpdateAuthorization(
                            voided.Id ?? order.AuthorizationId,
                            voided.Status,
                            ParsePayPalDate(voided.ExpirationTime));
                    }
                }
                catch (PayPalApiException ex) when (
                    ex.HasIssueContaining("ALREADY_VOIDED") ||
                    ex.Message.Contains("already voided", StringComparison.OrdinalIgnoreCase))
                {
                    // Idempotent: the hold is already released.
                }
                catch (PayPalApiException ex) when (
                    ex.HasIssueContaining("ALREADY_CAPTURED") ||
                    ex.HasIssueContaining("CAPTURED"))
                {
                    throw new PaymentOperationException(
                        409,
                        $"Order {order.Id} has already been captured and cannot be cancelled; use the refunds endpoint instead.",
                        "ALREADY_CAPTURED");
                }
                catch (PayPalApiException ex)
                {
                    var status = ex.StatusCode >= 500 ? 502 : 409;
                    throw new PaymentOperationException(
                        status,
                        $"PayPal could not void authorization {order.AuthorizationId} for order {order.Id}: {ex.ToOperatorMessage()}",
                        ex.ErrorName ?? "VOID_FAILED");
                }
            }

            order.MarkCancelled(DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Order {OrderId} cancelled", order.Id);
            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RefundOperationResult> RefundOrderAsync(
        int orderId,
        string callerId,
        bool isAdministrator,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var gate = OrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order == null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (!string.Equals(order.BuyerId, callerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw new PaymentOperationException(
                    400,
                    "An idempotency key is required for refunds (supply idempotencyKey in the body or an Idempotency-Key header).");
            }

            var key = idempotencyKey.Trim();
            var existingRefund = await _db.OrderRefunds
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key, cancellationToken);
            if (existingRefund != null)
            {
                return BuildRefundResult(order, existingRefund, idempotentReplay: true);
            }

            if (string.IsNullOrWhiteSpace(order.CaptureId))
            {
                throw new PaymentOperationException(
                    409,
                    $"Order {order.Id} has not been fulfilled/captured yet; only captured payments can be refunded.");
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? ConfiguredCurrency : order.Currency!;
            var captured = decimal.Round(
                order.CapturedAmount ?? order.Total(),
                2,
                MidpointRounding.AwayFromZero);
            var alreadyRefunded = decimal.Round(order.RefundedAmount, 2, MidpointRounding.AwayFromZero);
            var remaining = decimal.Round(captured - alreadyRefunded, 2, MidpointRounding.AwayFromZero);

            if (remaining <= 0)
            {
                throw new PaymentOperationException(
                    409,
                    $"Order {order.Id} is already fully refunded ({alreadyRefunded:0.00} of {captured:0.00} {currency}).",
                    "ALREADY_REFUNDED");
            }

            var requestedAmount = amount.HasValue
                ? decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero)
                : remaining;

            if (requestedAmount <= 0)
            {
                throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
            }

            if (requestedAmount > remaining)
            {
                throw new PaymentOperationException(
                    400,
                    $"Refund amount {requestedAmount:0.00} exceeds the remaining refundable amount {remaining:0.00} {currency} for order {order.Id}.");
            }

            var refundRequest = new PayPalRefundRequest
            {
                Amount = BuildMoney(currency, requestedAmount),
                CustomId = order.Id.ToString(CultureInfo.InvariantCulture),
                InvoiceId = order.InvoiceId,
                NoteToPayer = string.IsNullOrWhiteSpace(reason) ? null : reason
            };

            PayPalRefund refund;
            try
            {
                refund = await _paypal.RefundCaptureAsync(
                    order.CaptureId,
                    refundRequest,
                    BuildRefundRequestId(order, key),
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                var status = ex.StatusCode >= 500 ? 502 : 409;
                throw new PaymentOperationException(
                    status,
                    $"PayPal could not refund order {order.Id}: {ex.ToOperatorMessage()}",
                    ex.ErrorName ?? "REFUND_FAILED");
            }

            if (refund == null || string.IsNullOrWhiteSpace(refund.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a refund id.");
            }

            if (refund.Status is "FAILED" or "CANCELLED")
            {
                throw new PaymentOperationException(
                    409,
                    $"PayPal refund {refund.Id} for order {order.Id} ended with status {refund.Status}.",
                    "REFUND_FAILED");
            }

            var refundAmount = ParseMoney(refund.Amount) ?? requestedAmount;
            var refundCurrency = refund.Amount?.CurrencyCode ?? currency;
            var refundStatus = refund.Status ?? "COMPLETED";
            var refundFee = ParseMoney(refund.SellerPayableBreakdown?.PayPalFee);
            var refundNet = ParseMoney(refund.SellerPayableBreakdown?.NetAmount);

            var orderRefund = new OrderRefund(
                order.Id,
                refund.Id,
                key,
                refundAmount,
                refundCurrency,
                refundStatus,
                refundFee,
                refundNet);

            _db.OrderRefunds.Add(orderRefund);
            order.ApplyRefund(refundAmount, refundStatus);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Order {OrderId} refunded {RefundAmount} {Currency} via PayPal refund {RefundId}; total refunded {TotalRefunded}",
                order.Id,
                refundAmount,
                refundCurrency,
                refund.Id,
                order.RefundedAmount);

            return BuildRefundResult(order, orderRefund, idempotentReplay: false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Order>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Orders
            .AsNoTracking()
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(
        string ownerId,
        CardDetails card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        var normalized = NormalizeCard(card);
        var request = new PayPalCreatePaymentTokenRequest
        {
            Customer = new PayPalCustomer
            {
                MerchantCustomerId = StableCustomerId(ownerId)
            },
            PaymentSource = new PayPalVaultPaymentSource
            {
                Card = new PayPalCardRequest
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = BuildBillingAddress(normalized.BillingAddress, null)
                }
            }
        };

        PayPalPaymentTokenResponse response;
        try
        {
            response = await _paypal.CreatePaymentTokenAsync(
                request,
                $"esh-vault-{Guid.NewGuid():N}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            var status = ex.StatusCode >= 500 ? 502 : 422;
            throw new PaymentOperationException(
                status,
                $"PayPal could not save the card: {ex.ToOperatorMessage()}",
                ex.ErrorName ?? "VAULT_FAILED");
        }

        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a payment token id.");
        }

        var cardResponse = response.PaymentSource?.Card;
        var last4 = cardResponse?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4) && normalized.Number.Length >= 4)
        {
            last4 = normalized.Number[^4..];
        }

        var paymentMethod = new PaymentMethod(
            ownerId,
            response.Id,
            cardResponse?.Brand,
            last4,
            cardResponse?.Expiry ?? normalized.Expiry,
            cardResponse?.Name ?? normalized.Name);

        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Saved PayPal vault token {PaymentMethodId} for shopper {OwnerId} ({Brand} ending {Last4})",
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
        return await _db.PaymentMethods
            .AsNoTracking()
            .Where(pm => pm.OwnerId == ownerId)
            .OrderByDescending(pm => pm.CreatedAt)
            .ThenByDescending(pm => pm.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(
        int paymentMethodId,
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        var gate = PaymentMethodLock(paymentMethodId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var paymentMethod = await _db.PaymentMethods
                .FirstOrDefaultAsync(
                    pm => pm.Id == paymentMethodId && pm.OwnerId == ownerId,
                    cancellationToken);

            if (paymentMethod == null)
            {
                throw new PaymentOperationException(404, "Saved payment method not found.");
            }

            if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
            {
                try
                {
                    await _paypal.DeletePaymentTokenAsync(paymentMethod.CardId, cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.StatusCode == 404)
                {
                    // Already gone at PayPal; continue removing the local reference.
                }
                catch (PayPalApiException ex)
                {
                    var status = ex.StatusCode >= 500 ? 502 : 422;
                    throw new PaymentOperationException(
                        status,
                        $"PayPal could not delete the saved card: {ex.ToOperatorMessage()}",
                        ex.ErrorName ?? "VAULT_DELETE_FAILED");
                }
            }

            _db.PaymentMethods.Remove(paymentMethod);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Deleted saved payment method {PaymentMethodId} for shopper {OwnerId}",
                paymentMethodId,
                ownerId);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ReconciliationReport> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to < from)
        {
            throw new PaymentOperationException(400, "The 'to' date must be greater than or equal to the 'from' date.");
        }

        List<PayPalTransactionDetail> paypalDetails;
        try
        {
            paypalDetails = await _paypal.SearchTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            var status = ex.StatusCode >= 500 ? 502 : 422;
            throw new PaymentOperationException(
                status,
                $"PayPal transaction search failed: {ex.ToOperatorMessage()}",
                ex.ErrorName ?? "TRANSACTION_SEARCH_FAILED");
        }

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);

        var refunds = await _db.OrderRefunds
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var refundsByOrder = refunds
            .GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var identifiers = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            AddIdentifier(identifiers, order.PayPalOrderId, order);
            AddIdentifier(identifiers, order.AuthorizationId, order);
            AddIdentifier(identifiers, order.CaptureId, order);
            AddIdentifier(identifiers, order.InvoiceId, order);
        }

        foreach (var refund in refunds)
        {
            if (orders.FirstOrDefault(o => o.Id == refund.OrderId) is { } refundOrder)
            {
                AddIdentifier(identifiers, refund.RefundId, refundOrder);
            }
        }

        var report = new ReconciliationReport
        {
            From = from,
            To = to
        };

        var seenTransactions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedTransactionsByOrder = new Dictionary<int, List<string>>();

        foreach (var detail in paypalDetails)
        {
            var info = detail.TransactionInfo;
            if (info == null) continue;

            var dedupeKey = string.Join("|",
                info.TransactionId,
                info.TransactionEventCode,
                info.PayPalReferenceId,
                info.TransactionInitiationDate,
                info.TransactionAmount?.Value,
                info.TransactionAmount?.CurrencyCode);
            if (!seenTransactions.Add(dedupeKey))
            {
                continue;
            }

            Order? matchedOrder = null;
            foreach (var candidate in new[]
                     {
                         info.TransactionId,
                         info.PayPalReferenceId,
                         info.InvoiceId,
                         info.CustomField,
                         info.PaymentTrackingId
                     })
            {
                if (!string.IsNullOrWhiteSpace(candidate) &&
                    identifiers.TryGetValue(candidate, out var candidateOrder))
                {
                    matchedOrder = candidateOrder;
                    break;
                }
            }

            if (matchedOrder == null && !string.IsNullOrWhiteSpace(info.CustomField))
            {
                var transactionDate = ParsePayPalDate(info.TransactionInitiationDate);
                var candidateOrder = orders.FirstOrDefault(o =>
                    string.Equals(
                        o.Id.ToString(CultureInfo.InvariantCulture),
                        info.CustomField,
                        StringComparison.OrdinalIgnoreCase));
                if (candidateOrder != null &&
                    transactionDate.HasValue &&
                    transactionDate.Value >= candidateOrder.OrderDate.AddMinutes(-5))
                {
                    matchedOrder = candidateOrder;
                }
            }

            var item = new ReconciliationTransactionItem
            {
                TransactionId = info.TransactionId,
                TransactionStatus = info.TransactionStatus,
                TransactionEventCode = info.TransactionEventCode,
                TransactionAmount = ParseMoney(info.TransactionAmount),
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = ParseMoney(info.FeeAmount),
                TransactionInitiationDate = ParsePayPalDate(info.TransactionInitiationDate),
                TransactionUpdatedDate = ParsePayPalDate(info.TransactionUpdatedDate),
                PayPalReferenceId = info.PayPalReferenceId,
                PayPalReferenceIdType = info.PayPalReferenceIdType,
                InvoiceId = info.InvoiceId,
                CustomField = info.CustomField,
                MatchedOrderId = matchedOrder?.Id,
                Matched = matchedOrder != null,
                MatchStatus = matchedOrder != null ? "Matched" : "PayPalOnly"
            };

            report.PayPalTransactions.Add(item);
            if (matchedOrder != null && !string.IsNullOrWhiteSpace(info.TransactionId))
            {
                if (!matchedTransactionsByOrder.TryGetValue(matchedOrder.Id, out var list))
                {
                    list = new List<string>();
                    matchedTransactionsByOrder[matchedOrder.Id] = list;
                }
                list.Add(info.TransactionId);
            }
        }

        foreach (var order in orders)
        {
            var inRange = order.OrderDate >= from && order.OrderDate <= to;
            matchedTransactionsByOrder.TryGetValue(order.Id, out var matchedTx);
            var isMatched = matchedTx != null && matchedTx.Count > 0;
            if (!inRange && !isMatched)
            {
                continue;
            }

            var orderRefunds = refundsByOrder.TryGetValue(order.Id, out var orderRefundList)
                ? orderRefundList
                : new List<OrderRefund>();

            report.EshopOrders.Add(new ReconciliationOrderItem
            {
                OrderId = order.Id,
                Status = order.Status,
                PaymentStatus = order.PaymentStatus,
                Total = order.Total(),
                Currency = order.Currency ?? string.Empty,
                OrderDate = order.OrderDate,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId,
                InvoiceId = order.InvoiceId,
                RefundIds = orderRefunds.Select(r => r.RefundId).ToList(),
                MatchedTransactionIds = matchedTx ?? new List<string>(),
                Matched = isMatched,
                MatchStatus = isMatched ? "Matched" : "EshopOnly"
            });
        }

        report.Transactions = report.PayPalTransactions;
        report.Orders = report.EshopOrders;
        report.PayPalOnlyTransactions = report.PayPalTransactions.Where(t => !t.Matched).ToList();
        report.EshopOnlyOrders = report.EshopOrders.Where(o => !o.Matched).ToList();
        report.PayPalTransactionCount = report.PayPalTransactions.Count;
        report.EshopOrderCount = report.EshopOrders.Count;
        report.MatchedCount = report.PayPalTransactions.Count(t => t.Matched);
        report.PayPalOnlyCount = report.PayPalOnlyTransactions.Count;
        report.EshopOnlyCount = report.EshopOnlyOrders.Count;

        return report;
    }

    private static void AddIdentifier(Dictionary<string, Order> map, string? identifier, Order order)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return;
        map.TryAdd(identifier, order);
    }

    private async Task RenewAuthorizationAsync(Order order, CancellationToken cancellationToken)
    {
        var authorizationId = order.AuthorizationId;
        if (string.IsNullOrWhiteSpace(authorizationId))
        {
            throw new PaymentOperationException(
                409,
                $"Order {order.Id} has no PayPal authorization to renew. Operator action: cancel the order and have the shopper pay again.",
                "AUTHORIZATION_RENEWAL_FAILED");
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? ConfiguredCurrency : order.Currency!;
        try
        {
            var renewed = await _paypal.ReauthorizePaymentAsync(
                authorizationId,
                new PayPalReauthorizeRequest
                {
                    Amount = BuildMoney(currency, decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero))
                },
                $"esh-reauth-{order.Id}-{Guid.NewGuid():N}",
                cancellationToken);

            if (renewed == null || string.IsNullOrWhiteSpace(renewed.Id))
            {
                throw new PaymentOperationException(
                    409,
                    $"PayPal authorization {authorizationId} for order {order.Id} could not be renewed (PayPal returned no authorization). Operator action: cancel the order and have the shopper pay again.",
                    "AUTHORIZATION_RENEWAL_FAILED");
            }

            order.UpdateAuthorization(
                renewed.Id,
                renewed.Status ?? "CREATED",
                ParsePayPalDate(renewed.ExpirationTime));

            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Renewed stale PayPal authorization for order {OrderId}; authorization {AuthorizationId}, new expiry {Expiry}",
                order.Id,
                order.AuthorizationId,
                order.AuthorizationExpiresAt);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                409,
                $"PayPal authorization {authorizationId} for order {order.Id} has gone stale and could not be renewed ({ex.ToOperatorMessage()}). Operator action required: cancel the order and have the shopper pay again.",
                "AUTHORIZATION_RENEWAL_FAILED");
        }
    }

    private PaymentOperationException MapCaptureException(PayPalApiException ex, Order order)
    {
        if (IsExpiredAuthorizationError(ex))
        {
            return new PaymentOperationException(
                409,
                $"PayPal authorization {order.AuthorizationId} for order {order.Id} has expired and could not be renewed ({ex.ToOperatorMessage()}). Operator action required: cancel the order and have the shopper pay again.",
                "AUTHORIZATION_RENEWAL_FAILED");
        }

        if (ex.HasIssueContaining("VOIDED") || ex.HasIssueContaining("DENIED"))
        {
            return new PaymentOperationException(
                409,
                $"PayPal authorization {order.AuthorizationId} for order {order.Id} cannot be captured ({ex.ToOperatorMessage()}). Operator action required: cancel the order and have the shopper pay again.",
                "AUTHORIZATION_NOT_CAPTURABLE");
        }

        var status = ex.StatusCode >= 500 ? 502 : 409;
        return new PaymentOperationException(
            status,
            $"PayPal could not capture order {order.Id}: {ex.ToOperatorMessage()}",
            ex.ErrorName ?? "CAPTURE_FAILED");
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        return ex.HasIssueContaining("EXPIRED") ||
               ex.HasIssueContaining("REAUTHORIZE") ||
               ex.Message.Contains("expired", StringComparison.OrdinalIgnoreCase);
    }

    private PaymentOperationException MapPayPalException(PayPalApiException ex, string operation)
    {
        var status = ex.StatusCode >= 500 ? 502 : ex.StatusCode == 404 ? 404 : 422;
        return new PaymentOperationException(
            status,
            $"{operation} failed: {ex.ToOperatorMessage()}",
            ex.ErrorName ?? "PAYPAL_ERROR");
    }

    private static PayPalAuthorization? ExtractAuthorization(PayPalOrderResponse? response)
    {
        return response?.PurchaseUnits?
            .SelectMany(pu => pu.Payments?.Authorizations ?? Enumerable.Empty<PayPalAuthorization>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
    }

    private static void ValidateAuthorizationAmount(
        PayPalAuthorization authorization,
        string expectedCurrency,
        decimal expectedAmount,
        int orderId)
    {
        if (authorization.Amount == null) return;

        var authorizedAmount = ParseMoney(authorization.Amount);
        if (authorizedAmount.HasValue &&
            decimal.Round(authorizedAmount.Value, 2, MidpointRounding.AwayFromZero) !=
            decimal.Round(expectedAmount, 2, MidpointRounding.AwayFromZero))
        {
            throw new PaymentOperationException(
                502,
                $"PayPal authorized {authorizedAmount.Value:0.00} but order {orderId} total is {expectedAmount:0.00}.",
                "AUTHORIZATION_AMOUNT_MISMATCH");
        }

        if (!string.IsNullOrWhiteSpace(authorization.Amount.CurrencyCode) &&
            !string.Equals(authorization.Amount.CurrencyCode, expectedCurrency, StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                502,
                $"PayPal authorized in {authorization.Amount.CurrencyCode} but order {orderId} currency is {expectedCurrency}.",
                "AUTHORIZATION_CURRENCY_MISMATCH");
        }
    }

    private static RefundOperationResult BuildRefundResult(
        Order order,
        OrderRefund refund,
        bool idempotentReplay)
    {
        var captured = decimal.Round(
            order.CapturedAmount ?? order.Total(),
            2,
            MidpointRounding.AwayFromZero);
        var remaining = decimal.Round(captured - order.RefundedAmount, 2, MidpointRounding.AwayFromZero);

        return new RefundOperationResult
        {
            OrderId = order.Id,
            RefundId = refund.RefundId,
            IdempotencyKey = refund.IdempotencyKey,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundable = remaining < 0 ? 0 : remaining,
            PaymentStatus = order.PaymentStatus,
            PayPalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount,
            IdempotentReplay = idempotentReplay
        };
    }

    private static string BuildRefundRequestId(Order order, string idempotencyKey)
    {
        var raw = $"esh-refund-{order.InvoiceId}-{idempotencyKey}";
        if (raw.Length <= 108) return raw;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        return $"esh-refund-{order.Id}-{hash}";
    }

    private static string StableCustomerId(string ownerId)
    {
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(ownerId.Trim().ToLowerInvariant())))
            .ToLowerInvariant();
        return $"esh-{hash[..60]}";
    }

    private static CardDetails NormalizeCard(CardDetails card)
    {
        if (card == null)
        {
            throw new PaymentOperationException(400, "Card details are required.");
        }

        var number = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        var securityCode = new string((card.SecurityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException(400, "Card security code must contain 3 or 4 digits.");
        }

        var name = (card.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "eShop Shopper";
        }

        return new CardDetails
        {
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            Name = name,
            BillingAddress = card.BillingAddress
        };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentOperationException(400, "Card expiry is required in YYYY-MM format.");
        }

        string? year = null;
        string? month = null;

        if (value.Length == 7 && value[4] == '-')
        {
            year = value[..4];
            month = value[5..];
        }
        else if (value.Length == 7 && value[4] == '/')
        {
            year = value[..4];
            month = value[5..];
        }
        else if (value.Length == 7 && value[2] == '/')
        {
            month = value[..2];
            year = value[3..];
        }
        else if (value.Length == 7 && value[2] == '-')
        {
            month = value[..2];
            year = value[3..];
        }
        else if (value.Length == 5 && value[2] == '/')
        {
            month = value[..2];
            year = "20" + value[3..];
        }
        else if (value.Length == 5 && value[2] == '-')
        {
            month = value[..2];
            year = "20" + value[3..];
        }

        if (year == null || month == null ||
            !int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out var yearNumber) ||
            !int.TryParse(month, NumberStyles.None, CultureInfo.InvariantCulture, out var monthNumber) ||
            yearNumber < 2000 || yearNumber > 9999 ||
            monthNumber < 1 || monthNumber > 12)
        {
            throw new PaymentOperationException(400, "Card expiry must be a valid future date in YYYY-MM format.");
        }

        return $"{yearNumber:0000}-{monthNumber:00}";
    }

    private static PayPalAddress? BuildBillingAddress(CardBillingAddress? billingAddress, Address? orderAddress)
    {
        if (billingAddress != null)
        {
            var address = new PayPalAddress
            {
                AddressLine1 = NullIfWhiteSpace(billingAddress.AddressLine1),
                AddressLine2 = NullIfWhiteSpace(billingAddress.AddressLine2),
                AdminArea2 = NullIfWhiteSpace(billingAddress.City),
                AdminArea1 = NullIfWhiteSpace(billingAddress.State),
                PostalCode = NullIfWhiteSpace(billingAddress.PostalCode),
                CountryCode = NormalizeCountryCode(billingAddress.CountryCode)
            };

            if (string.IsNullOrWhiteSpace(address.AddressLine1) &&
                string.IsNullOrWhiteSpace(address.AdminArea2) &&
                string.IsNullOrWhiteSpace(address.PostalCode) &&
                string.IsNullOrWhiteSpace(address.AdminArea1))
            {
                return null;
            }

            return address;
        }

        if (orderAddress != null)
        {
            return new PayPalAddress
            {
                AddressLine1 = NullIfWhiteSpace(orderAddress.Street),
                AdminArea2 = NullIfWhiteSpace(orderAddress.City),
                AdminArea1 = NullIfWhiteSpace(orderAddress.State),
                PostalCode = NullIfWhiteSpace(orderAddress.ZipCode),
                CountryCode = NormalizeCountryCode(orderAddress.Country)
            };
        }

        return null;
    }

    private static string NormalizeCountryCode(string? country)
    {
        var value = (country ?? string.Empty).Trim();
        if (value.Length == 2)
        {
            return value.ToUpperInvariant();
        }

        return value.ToUpperInvariant() switch
        {
            "USA" or "UNITED STATES" or "UNITED STATES OF AMERICA" => "US",
            "UK" or "UNITED KINGDOM" or "GREAT BRITAIN" => "GB",
            "CANADA" => "CA",
            "AUSTRALIA" => "AU",
            "GERMANY" => "DE",
            "FRANCE" => "FR",
            "SPAIN" => "ES",
            "ITALY" => "IT",
            "NETHERLANDS" => "NL",
            _ => "US"
        };
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static PayPalMoney BuildMoney(string currency, decimal amount)
    {
        return new PayPalMoney
        {
            CurrencyCode = currency,
            Value = decimal.Round(amount, 2, MidpointRounding.AwayFromZero)
                .ToString("0.00", CultureInfo.InvariantCulture)
        };
    }

    private static decimal? ParseMoney(PayPalMoney? money)
    {
        if (money == null || string.IsNullOrWhiteSpace(money.Value)) return null;
        if (decimal.TryParse(
                money.Value,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var value))
        {
            return decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        }
        return null;
    }

    private static DateTimeOffset? ParsePayPalDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return parsed;
        }
        return null;
    }
}
