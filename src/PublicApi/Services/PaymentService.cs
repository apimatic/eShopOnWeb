using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Services;

public sealed class PaymentService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();
    private static readonly Regex ExpiryRegex = new("^[0-9]{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    private readonly CatalogContext _context;
    private readonly PayPalClient _paypal;
    private readonly PayPalOptions _options;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        PayPalClient paypal,
        IOptions<PayPalOptions> options,
        IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _paypal = paypal;
        _options = options.Value;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    public async Task<OrderDto> CreateOrderAsync(
        string buyerId,
        CreateOrderRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || request.Items is null || request.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one catalog item is required.");
        }

        var grouped = new Dictionary<int, int>();
        foreach (var item in request.Items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "Each item must have a positive catalogItemId.");
            }

            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "Each item must have a positive quantity.");
            }

            grouped[item.CatalogItemId] = grouped.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var ids = grouped.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(i => ids.Contains(i.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.Where(id => catalogItems.All(i => i.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(
                400,
                $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var id in ids)
        {
            var catalogItem = catalogItems.First(i => i.Id == id);
            var itemOrdered = new CatalogItemOrdered(
                catalogItem.Id,
                catalogItem.Name,
                _uriComposer.ComposePicUri(catalogItem.PictureUri));
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, grouped[id]));
        }

        var shipping = request.ShippingAddress;
        var address = new Address(
            shipping?.Street ?? string.Empty,
            shipping?.City ?? string.Empty,
            shipping?.State ?? string.Empty,
            shipping?.Country ?? string.Empty,
            shipping?.ZipCode ?? string.Empty);

        var order = new Order(buyerId, address, orderItems);
        await _context.Orders.AddAsync(order, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        var payment = new OrderPayment(order.Id, _options.EffectiveCurrency);
        await _context.OrderPayments.AddAsync(payment, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        return BuildOrderDto(order, payment, new List<PaymentRefund>());
    }

    public async Task<OrderDto> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderRequest request,
        CancellationToken cancellationToken)
    {
        return await WithLockAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            var payment = await GetPaymentAsync(orderId, cancellationToken);
            if (payment is null)
            {
                payment = new OrderPayment(order.Id, _options.EffectiveCurrency);
                await _context.OrderPayments.AddAsync(payment, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
            }

            if (payment.Status == PaymentStatus.Cancelled || order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "Order has been cancelled and cannot be paid.");
            }

            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId) && payment.Status != PaymentStatus.Cancelled)
            {
                return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
            }

            if (order.Status == OrderStatus.Fulfilled ||
                order.Status == OrderStatus.PartiallyRefunded ||
                order.Status == OrderStatus.Refunded)
            {
                return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
            }

            var savedId = request?.PaymentMethodId ?? request?.SavedPaymentMethodId;
            var hasSaved = savedId.HasValue && savedId.Value > 0;
            var hasCard = request?.Card is not null && !string.IsNullOrWhiteSpace(request.Card.Number);
            if (hasSaved && hasCard)
            {
                throw new PaymentOperationException(
                    400,
                    "Provide either card details or paymentMethodId, not both.");
            }

            if (!hasSaved && !hasCard)
            {
                throw new PaymentOperationException(400, "Provide card details or paymentMethodId.");
            }

            PayPalCardRequest cardRequest;
            int? savedPaymentMethodId = null;
            string? savedBrand = null;
            string? savedLast4 = null;
            string? oneOffLast4 = null;

            if (hasSaved)
            {
                var saved = await _context.SavedPaymentMethods
                    .FirstOrDefaultAsync(p => p.Id == savedId!.Value && p.OwnerId == buyerId, cancellationToken);
                if (saved is null)
                {
                    throw new PaymentOperationException(404, "Saved payment method not found.");
                }

                cardRequest = new PayPalCardRequest { VaultId = saved.PayPalTokenId };
                savedPaymentMethodId = saved.Id;
                savedBrand = saved.Brand;
                savedLast4 = saved.Last4;
            }
            else
            {
                var validated = ValidateCard(request!.Card!);
                cardRequest = validated.Request;
                oneOffLast4 = validated.Number[^4..];
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency)
                ? _options.EffectiveCurrency
                : payment.Currency;
            var amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
            if (amount <= 0m)
            {
                throw new PaymentOperationException(400, "Order total must be greater than zero.");
            }

            if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
            {
                var attemptId = Guid.NewGuid().ToString("N");
                var customId = $"eshop-order-{order.Id}-{attemptId}";
                var invoiceId = $"eshop-invoice-{order.Id}-{attemptId}";
                var createRequest = new PayPalCreateOrderRequest
                {
                    Intent = "AUTHORIZE",
                    PurchaseUnits = new List<PayPalPurchaseUnitRequest>
                    {
                        new()
                        {
                            Amount = BuildMoney(currency, amount),
                            CustomId = customId,
                            InvoiceId = invoiceId,
                            Description = $"eShopOnWeb order {order.Id}"
                        }
                    }
                };

                var created = await CallPayPalAsync(
                    () => _paypal.CreateOrderAsync(
                        createRequest,
                        $"create-order-{payment.Id}-{attemptId}",
                        cancellationToken));

                if (string.IsNullOrWhiteSpace(created.Id))
                {
                    throw new PaymentOperationException(502, "PayPal did not return an order id.");
                }

                payment.SetPayPalOrder(created.Id!, customId, invoiceId);
                await _context.SaveChangesAsync(cancellationToken);
            }

            var authorizeRequest = new PayPalAuthorizeOrderRequest
            {
                PaymentSource = new PayPalPaymentSourceRequest { Card = cardRequest }
            };

            var authorized = await CallPayPalAsync(
                () => _paypal.AuthorizeOrderAsync(
                    payment.PayPalOrderId!,
                    authorizeRequest,
                    $"authorize-order-{payment.Id}-{payment.PayPalOrderId}",
                    cancellationToken));

            if (string.Equals(authorized.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                authorized.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true)
            {
                throw new PaymentOperationException(
                    422,
                    "PayPal requires shopper approval in a browser (payer action) for this card. " +
                    "Browser approval is not supported by this API.");
            }

            var authorization = FindAuthorization(authorized);
            if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                throw new PaymentOperationException(
                    502,
                    $"PayPal did not return an authorization (order status: {authorized.Status ?? "unknown"}).");
            }

            if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422, "PayPal denied the authorization.");
            }

            if (string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(409, "PayPal reported the authorization as voided.");
            }

            var authorizedAmount = ParseMoney(authorization.Amount?.Value) ?? amount;
            if (Math.Abs(authorizedAmount - amount) > 0.005m)
            {
                throw new PaymentOperationException(
                    502,
                    $"PayPal authorized {FormatAmount(authorizedAmount, currency)} but the order total is " +
                    $"{FormatAmount(amount, currency)}.");
            }

            var brand = authorized.PaymentSource?.Card?.Brand ?? savedBrand;
            var last4 = authorized.PaymentSource?.Card?.LastDigits ?? savedLast4 ?? oneOffLast4;

            payment.MarkAuthorized(
                authorization.Id!,
                authorization.Status ?? "CREATED",
                ParseDate(authorization.CreateTime) ?? DateTimeOffset.UtcNow,
                ParseDate(authorization.ExpirationTime),
                authorizedAmount,
                brand,
                last4,
                savedPaymentMethodId);
            order.MarkAuthorized();
            await _context.SaveChangesAsync(cancellationToken);

            return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
        });
    }

    public async Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await WithLockAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            var payment = await GetPaymentAsync(orderId, cancellationToken);
            if (payment is null)
            {
                throw new PaymentOperationException(409, "Order has no payment record.");
            }

            if (!string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                if (IsCapturedOrRefundedStatus(payment.CaptureStatus) ||
                    order.Status == OrderStatus.Fulfilled ||
                    order.Status == OrderStatus.PartiallyRefunded ||
                    order.Status == OrderStatus.Refunded)
                {
                    return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
                }

                var existingCapture = await CallPayPalAsync(
                    () => _paypal.GetCaptureAsync(payment.CaptureId!, cancellationToken));
                ApplyCaptureResult(order, payment, existingCapture, payment.AuthorizedAmount ?? order.Total());
                await _context.SaveChangesAsync(cancellationToken);

                if (IsCapturedOrRefundedStatus(payment.CaptureStatus))
                {
                    return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
                }

                if (IsTerminalFailedCaptureStatus(payment.CaptureStatus))
                {
                    throw new PaymentOperationException(
                        422,
                        $"PayPal capture {payment.CaptureId} ended with status {payment.CaptureStatus}.");
                }

                throw new PaymentOperationException(
                    409,
                    $"PayPal capture {payment.CaptureId} is {payment.CaptureStatus}; retry fulfilment when it completes.");
            }

            if (payment.Status == PaymentStatus.Cancelled || order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "Cannot fulfil a cancelled order.");
            }

            if (string.IsNullOrWhiteSpace(payment.AuthorizationId) ||
                payment.Status == PaymentStatus.AwaitingPayment ||
                order.Status == OrderStatus.AwaitingPayment)
            {
                throw new PaymentOperationException(409, "Order has not been authorized and cannot be fulfilled.");
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency)
                ? _options.EffectiveCurrency
                : payment.Currency;
            var amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);

            var authorization = await CallPayPalAsync(
                () => _paypal.GetAuthorizationAsync(payment.AuthorizationId!, cancellationToken));
            var authorizationStatus = authorization.Status ?? payment.AuthorizationStatus ?? "CREATED";

            if (string.Equals(authorizationStatus, "CAPTURED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(authorizationStatus, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                var captureFromOrder = await TryGetCaptureFromOrderAsync(payment.PayPalOrderId, cancellationToken);
                if (captureFromOrder is not null)
                {
                    ApplyCaptureResult(order, payment, captureFromOrder, payment.AuthorizedAmount ?? amount);
                    await _context.SaveChangesAsync(cancellationToken);
                    if (string.Equals(payment.CaptureStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase))
                    {
                        return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
                    }
                }

                throw new PaymentOperationException(
                    409,
                    $"PayPal authorization {payment.AuthorizationId} is already {authorizationStatus}.");
            }

            if (string.Equals(authorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(authorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    409,
                    $"PayPal authorization {payment.AuthorizationId} is {authorizationStatus} and cannot be captured.");
            }

            var now = DateTimeOffset.UtcNow;
            var createdAt = ParseDate(authorization.CreateTime) ?? payment.AuthorizationCreatedAt ?? now;
            var expiresAt = ParseDate(authorization.ExpirationTime) ?? payment.AuthorizationExpiresAt;

            if (expiresAt.HasValue && now >= expiresAt.Value)
            {
                throw new PaymentOperationException(
                    422,
                    $"PayPal authorization {payment.AuthorizationId} expired at " +
                    $"{expiresAt.Value.UtcDateTime:O} and can no longer be renewed. " +
                    "Cancel the order and request a new payment from the shopper.");
            }

            var currentAuthorizationId = payment.AuthorizationId!;
            if (now >= createdAt.AddDays(3))
            {
                currentAuthorizationId = await RenewAuthorizationAsync(
                    payment,
                    amount,
                    currency,
                    currentAuthorizationId,
                    cancellationToken);
            }

            var captureRequest = new PayPalCaptureRequest
            {
                Amount = BuildMoney(currency, amount),
                FinalCapture = true
            };

            PayPalCapture capture;
            try
            {
                capture = await _paypal.CaptureAuthorizationAsync(
                    currentAuthorizationId,
                    captureRequest,
                    $"capture-{payment.Id}-{currentAuthorizationId}",
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (IsStaleAuthorizationError(ex))
            {
                currentAuthorizationId = await RenewAuthorizationAsync(
                    payment,
                    amount,
                    currency,
                    currentAuthorizationId,
                    cancellationToken);
                capture = await CallPayPalAsync(
                    () => _paypal.CaptureAuthorizationAsync(
                        currentAuthorizationId,
                        captureRequest,
                        $"capture-{payment.Id}-{currentAuthorizationId}",
                        cancellationToken));
            }
            catch (PayPalApiException ex)
            {
                throw Translate(ex);
            }

            if (string.IsNullOrWhiteSpace(capture.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a capture id.");
            }

            var captureStatus = capture.Status ?? "UNKNOWN";
            var capturedAmount = ParseMoney(capture.Amount?.Value) ?? amount;
            var paypalFee = ParseMoney(capture.SellerReceivableBreakdown?.PayPalFee?.Value);
            var netAmount = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value);

            if (string.Equals(captureStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(capturedAmount - amount) > 0.005m)
            {
                payment.RecordCapture(capture.Id!, captureStatus, capturedAmount, paypalFee, netAmount);
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(
                    502,
                    $"PayPal captured {FormatAmount(capturedAmount, currency)} but the order total is " +
                    $"{FormatAmount(amount, currency)}.");
            }

            ApplyCaptureResult(order, payment, capture, amount);
            await _context.SaveChangesAsync(cancellationToken);

            if (!string.Equals(payment.CaptureStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase))
            {
                if (IsTerminalFailedCaptureStatus(payment.CaptureStatus))
                {
                    throw new PaymentOperationException(
                        422,
                        $"PayPal capture {capture.Id} ended with status {payment.CaptureStatus}.");
                }

                throw new PaymentOperationException(
                    409,
                    $"PayPal capture {capture.Id} is {payment.CaptureStatus}; retry fulfilment when it completes.");
            }

            return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
        });
    }

    public async Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await WithLockAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            var payment = await GetPaymentAsync(orderId, cancellationToken);
            if (order.Status == OrderStatus.Cancelled || payment?.Status == PaymentStatus.Cancelled)
            {
                return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
            }

            if (payment?.CaptureId is not null ||
                order.Status == OrderStatus.Fulfilled ||
                order.Status == OrderStatus.PartiallyRefunded ||
                order.Status == OrderStatus.Refunded ||
                payment?.Status == PaymentStatus.Captured ||
                payment?.Status == PaymentStatus.PartiallyRefunded ||
                payment?.Status == PaymentStatus.Refunded)
            {
                throw new PaymentOperationException(
                    409,
                    "Order has already been fulfilled and cannot be cancelled; use refunds instead.");
            }

            if (payment is not null &&
                !string.IsNullOrWhiteSpace(payment.AuthorizationId) &&
                payment.Status == PaymentStatus.Authorized)
            {
                var authorization = await CallPayPalAsync(
                    () => _paypal.GetAuthorizationAsync(payment.AuthorizationId!, cancellationToken));
                var status = authorization.Status ?? payment.AuthorizationStatus ?? "CREATED";

                if (string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    payment.MarkAuthorizationVoided();
                    order.MarkCancelled();
                    await _context.SaveChangesAsync(cancellationToken);
                    return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
                }

                if (string.Equals(status, "CAPTURED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentOperationException(
                        409,
                        "Order payment has already been captured and cannot be cancelled; use refunds instead.");
                }

                if (string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase))
                {
                    payment.MarkCancelledWithoutPayment();
                    order.MarkCancelled();
                    await _context.SaveChangesAsync(cancellationToken);
                    return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
                }

                await CallPayPalAsync(async () =>
                {
                    await _paypal.VoidAuthorizationAsync(
                        payment.AuthorizationId!,
                        $"void-{payment.Id}-{payment.AuthorizationId}",
                        cancellationToken);
                    return true;
                });

                payment.MarkAuthorizationVoided();
                order.MarkCancelled();
                await _context.SaveChangesAsync(cancellationToken);
                return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
            }

            payment?.MarkCancelledWithoutPayment();
            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);
            return BuildOrderDto(order, payment, await GetRefundsAsync(orderId, cancellationToken));
        });
    }

    public async Task<RefundResultDto> RefundOrderAsync(
        string buyerId,
        int orderId,
        RefundOrderRequest request,
        string? headerIdempotencyKey,
        CancellationToken cancellationToken)
    {
        return await WithLockAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            var payment = await GetPaymentAsync(orderId, cancellationToken);
            if (payment is null ||
                string.IsNullOrWhiteSpace(payment.CaptureId) ||
                !IsCapturedOrRefundedStatus(payment.CaptureStatus) ||
                order.Status == OrderStatus.AwaitingPayment ||
                order.Status == OrderStatus.Authorized ||
                order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "Order has not been fulfilled/captured and cannot be refunded.");
            }

            var idempotencyKey = request?.IdempotencyKey ?? headerIdempotencyKey;
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw new PaymentOperationException(
                    400,
                    "An idempotency key is required (body.idempotencyKey or Idempotency-Key header).");
            }

            idempotencyKey = idempotencyKey.Trim();
            if (idempotencyKey.Length > 200)
            {
                throw new PaymentOperationException(400, "The idempotency key must be at most 200 characters.");
            }

            var refunds = await GetRefundsAsync(orderId, cancellationToken);
            var existing = refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return BuildRefundResult(existing, order, payment, refunds);
            }

            var captured = payment.CapturedAmount ?? 0m;
            if (captured <= 0m)
            {
                throw new PaymentOperationException(409, "The payment has no captured amount to refund.");
            }

            var refundedSoFar = SumActiveRefunds(refunds);
            var remaining = captured - refundedSoFar;
            if (remaining <= 0m)
            {
                throw new PaymentOperationException(409, "Order has already been fully refunded.");
            }

            decimal refundAmount;
            if (request?.Amount.HasValue == true)
            {
                refundAmount = decimal.Round(request.Amount.Value, 2, MidpointRounding.AwayFromZero);
                if (refundAmount <= 0m)
                {
                    throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
                }

                if (refundAmount > remaining)
                {
                    throw new PaymentOperationException(
                        409,
                        $"Refund amount {FormatAmount(refundAmount, payment.Currency)} exceeds the remaining " +
                        $"refundable amount {FormatAmount(remaining, payment.Currency)}.");
                }
            }
            else
            {
                refundAmount = remaining;
            }

            var refundRequest = new PayPalRefundRequest
            {
                Amount = BuildMoney(payment.Currency, refundAmount),
                CustomId = Truncate(payment.CustomId, 127),
                NoteToPayer = Truncate(request?.Reason, 255)
            };

            var requestId = $"refund-{payment.CaptureId}-{Sha256Hex(idempotencyKey)[..32]}";
            var paypalRefund = await CallPayPalAsync(
                () => _paypal.RefundCaptureAsync(payment.CaptureId!, refundRequest, requestId, cancellationToken));

            if (string.IsNullOrWhiteSpace(paypalRefund.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a refund id.");
            }

            var refundStatus = paypalRefund.Status ?? "COMPLETED";
            var responseAmount = ParseMoney(paypalRefund.Amount?.Value) ?? refundAmount;
            var fee = ParseMoney(paypalRefund.SellerPayableBreakdown?.PayPalFee?.Value);
            var net = ParseMoney(paypalRefund.SellerPayableBreakdown?.NetAmount?.Value);
            var totalFromPayPal = ParseMoney(paypalRefund.SellerPayableBreakdown?.TotalRefundedAmount?.Value);

            var refund = new PaymentRefund(
                order.Id,
                idempotencyKey,
                paypalRefund.Id!,
                responseAmount,
                payment.Currency,
                refundStatus,
                fee,
                net);
            await _context.PaymentRefunds.AddAsync(refund, cancellationToken);

            if (string.Equals(refundStatus, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(refundStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(422, $"PayPal refund {paypalRefund.Id} ended with status {refundStatus}.");
            }

            var totalRefunded = totalFromPayPal ?? (refundedSoFar + responseAmount);
            if (totalRefunded < refundedSoFar + responseAmount)
            {
                totalRefunded = refundedSoFar + responseAmount;
            }

            try
            {
                var capture = await _paypal.GetCaptureAsync(payment.CaptureId!, cancellationToken);
                if (!string.IsNullOrWhiteSpace(capture.Status))
                {
                    payment.UpdateCaptureStatus(capture.Status!);
                }
            }
            catch (PayPalApiException)
            {
                // The refund itself succeeded; capture status refresh is best effort.
            }
            catch (HttpRequestException)
            {
                // The refund itself succeeded; capture status refresh is best effort.
            }

            payment.UpdateRefundedAmount(totalRefunded);
            order.MarkRefunded(totalRefunded, captured);
            await _context.SaveChangesAsync(cancellationToken);

            var allRefunds = await GetRefundsAsync(orderId, cancellationToken);
            return BuildRefundResult(refund, order, payment, allRefunds);
        });
    }

    public async Task<MyOrdersResponse> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken)
    {
        var orders = await _context.Orders
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = orderIds.Count == 0
            ? new List<OrderPayment>()
            : await _context.OrderPayments.Where(p => orderIds.Contains(p.OrderId)).ToListAsync(cancellationToken);
        var refunds = orderIds.Count == 0
            ? new List<PaymentRefund>()
            : await _context.PaymentRefunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(cancellationToken);

        var response = new MyOrdersResponse();
        foreach (var order in orders)
        {
            var payment = payments.FirstOrDefault(p => p.OrderId == order.Id);
            var orderRefunds = refunds
                .Where(r => r.OrderId == order.Id)
                .OrderBy(r => r.CreatedAt)
                .ToList();
            response.Orders.Add(BuildOrderDto(order, payment, orderRefunds));
        }

        return response;
    }

    public async Task<SavedPaymentMethodDto> SavePaymentMethodAsync(
        string ownerId,
        SavePaymentMethodRequest request,
        CancellationToken cancellationToken)
    {
        var card = ResolveCardForSave(request);
        var validated = ValidateCard(card);

        var tokenRequest = new PayPalCreatePaymentTokenRequest
        {
            Customer = new PayPalCustomerRequest
            {
                MerchantCustomerId = BuildMerchantCustomerId(ownerId)
            },
            PaymentSource = new PayPalPaymentSourceRequest
            {
                Card = validated.Request
            }
        };

        var response = await CallPayPalAsync(
            () => _paypal.CreatePaymentTokenAsync(
                tokenRequest,
                $"vault-{Guid.NewGuid():N}",
                cancellationToken));

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a payment token id.");
        }

        var cardResponse = response.PaymentSource?.Card;
        var last4 = !string.IsNullOrWhiteSpace(cardResponse?.LastDigits)
            ? cardResponse!.LastDigits!
            : validated.Number[^4..];
        var brand = cardResponse?.Brand;
        var expiry = !string.IsNullOrWhiteSpace(cardResponse?.Expiry)
            ? cardResponse!.Expiry!
            : validated.Request.Expiry;

        var entity = new SavedPaymentMethod(
            ownerId,
            response.Id!,
            response.Customer?.Id,
            brand,
            last4,
            expiry);
        await _context.SavedPaymentMethods.AddAsync(entity, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        return MapSavedPaymentMethod(entity);
    }

    public async Task<PaymentMethodsResponse> GetPaymentMethodsAsync(
        string ownerId,
        CancellationToken cancellationToken)
    {
        var methods = await _context.SavedPaymentMethods
            .Where(p => p.OwnerId == ownerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        var response = new PaymentMethodsResponse();
        response.PaymentMethods.AddRange(methods.Select(MapSavedPaymentMethod));
        return response;
    }

    public async Task DeletePaymentMethodAsync(
        string ownerId,
        int paymentMethodId,
        CancellationToken cancellationToken)
    {
        await WithLockAsync($"payment-method-{paymentMethodId}", async () =>
        {
            var entity = await _context.SavedPaymentMethods
                .FirstOrDefaultAsync(p => p.Id == paymentMethodId && p.OwnerId == ownerId, cancellationToken);
            if (entity is null)
            {
                throw new PaymentOperationException(404, "Payment method not found.");
            }

            try
            {
                await _paypal.DeletePaymentTokenAsync(entity.PayPalTokenId, cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone at PayPal; still remove the local record.
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning(
                    "PayPal delete payment token failed for local payment method {PaymentMethodId}: {Error}",
                    paymentMethodId,
                    ex.Message);
            }
            catch (HttpRequestException)
            {
                _logger.LogWarning(
                    "PayPal could not be reached while deleting payment method {PaymentMethodId}.",
                    paymentMethodId);
            }

            _context.SavedPaymentMethods.Remove(entity);
            await _context.SaveChangesAsync(cancellationToken);
            return true;
        });
    }

    public async Task<ReconciliationResponse> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (fromUtc >= toUtc)
        {
            throw new PaymentOperationException(400, "'from' must be earlier than 'to'.");
        }

        var details = await FetchAllTransactionsAsync(fromUtc, toUtc, cancellationToken);

        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);
        var payments = await _context.OrderPayments.ToListAsync(cancellationToken);
        var refunds = await _context.PaymentRefunds.ToListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var paymentsByOrderId = payments.GroupBy(p => p.OrderId).ToDictionary(g => g.Key, g => g.First());

        var customMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var invoiceMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var idMap = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var payment in payments)
        {
            if (!string.IsNullOrWhiteSpace(payment.CustomId)) customMap.TryAdd(payment.CustomId!, payment.OrderId);
            if (!string.IsNullOrWhiteSpace(payment.InvoiceId)) invoiceMap.TryAdd(payment.InvoiceId!, payment.OrderId);
            if (!string.IsNullOrWhiteSpace(payment.PayPalOrderId)) idMap.TryAdd(payment.PayPalOrderId!, payment.OrderId);
            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId)) idMap.TryAdd(payment.AuthorizationId!, payment.OrderId);
            if (!string.IsNullOrWhiteSpace(payment.CaptureId)) idMap.TryAdd(payment.CaptureId!, payment.OrderId);
        }

        foreach (var refund in refunds)
        {
            if (!string.IsNullOrWhiteSpace(refund.PayPalRefundId))
            {
                idMap.TryAdd(refund.PayPalRefundId!, refund.OrderId);
            }
        }

        var transactions = new List<ReconciliationTransactionDto>();
        var matchedOrderTransactions = new Dictionary<int, List<string>>();

        foreach (var detail in details)
        {
            var info = detail.TransactionInfo;
            if (info is null) continue;

            int? matchedOrderId = null;
            string? matchSource = null;

            if (!string.IsNullOrWhiteSpace(info.CustomField) &&
                customMap.TryGetValue(info.CustomField!, out var customOrderId))
            {
                matchedOrderId = customOrderId;
                matchSource = "custom_id";
            }
            else if (!string.IsNullOrWhiteSpace(info.InvoiceId) &&
                     invoiceMap.TryGetValue(info.InvoiceId!, out var invoiceOrderId))
            {
                matchedOrderId = invoiceOrderId;
                matchSource = "invoice_id";
            }
            else if (!string.IsNullOrWhiteSpace(info.TransactionId) &&
                     idMap.TryGetValue(info.TransactionId!, out var transactionOrderId))
            {
                matchedOrderId = transactionOrderId;
                matchSource = "transaction_id";
            }
            else if (!string.IsNullOrWhiteSpace(info.PayPalReferenceId) &&
                     idMap.TryGetValue(info.PayPalReferenceId!, out var referenceOrderId))
            {
                matchedOrderId = referenceOrderId;
                matchSource = "paypal_reference_id";
            }

            var dto = new ReconciliationTransactionDto
            {
                TransactionId = info.TransactionId,
                PayPalReferenceId = info.PayPalReferenceId,
                PayPalReferenceIdType = info.PayPalReferenceIdType,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                Amount = ParseMoney(info.TransactionAmount?.Value),
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = ParseMoney(info.FeeAmount?.Value),
                FeeCurrency = info.FeeAmount?.CurrencyCode,
                InitiationDate = info.TransactionInitiationDate,
                InvoiceId = info.InvoiceId,
                CustomId = info.CustomField,
                InstrumentType = info.InstrumentType,
                InstrumentSubType = info.InstrumentSubType,
                MatchedOrderId = matchedOrderId,
                MatchSource = matchSource
            };
            transactions.Add(dto);

            if (matchedOrderId.HasValue && !string.IsNullOrWhiteSpace(info.TransactionId))
            {
                if (!matchedOrderTransactions.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedOrderTransactions[matchedOrderId.Value] = list;
                }
                list.Add(info.TransactionId!);
            }
        }

        var ordersInRange = orders
            .Where(o => o.OrderDate >= fromUtc && o.OrderDate <= toUtc)
            .ToList();

        var response = new ReconciliationResponse
        {
            From = fromUtc,
            To = toUtc,
            PayPalTransactionCount = transactions.Count,
            EshopOrderCount = ordersInRange.Count,
            Transactions = transactions,
            UnmatchedPayPalTransactions = transactions.Where(t => !t.MatchedOrderId.HasValue).ToList()
        };

        foreach (var pair in matchedOrderTransactions)
        {
            if (!ordersById.TryGetValue(pair.Key, out var order)) continue;
            paymentsByOrderId.TryGetValue(order.Id, out var payment);
            var dto = MapReconciliationOrder(order, payment, pair.Value.Distinct().ToList());
            response.MatchedOrders.Add(dto);
        }

        foreach (var order in ordersInRange)
        {
            if (matchedOrderTransactions.ContainsKey(order.Id)) continue;
            paymentsByOrderId.TryGetValue(order.Id, out var payment);
            var expectsPayment = payment is not null &&
                (payment.Status != PaymentStatus.AwaitingPayment && payment.Status != PaymentStatus.Cancelled ||
                 !string.IsNullOrWhiteSpace(payment.PayPalOrderId) ||
                 !string.IsNullOrWhiteSpace(payment.AuthorizationId) ||
                 !string.IsNullOrWhiteSpace(payment.CaptureId));
            if (!expectsPayment) continue;

            response.UnmatchedOrders.Add(MapReconciliationOrder(order, payment, new List<string>()));
        }

        return response;
    }

    private async Task<List<PayPalTransactionDetail>> FetchAllTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var windows = new List<(DateTimeOffset From, DateTimeOffset To)>();
        var cursor = from;
        while (cursor < to)
        {
            var next = cursor.AddDays(30);
            if (next >= to || to - next < TimeSpan.FromSeconds(1))
            {
                next = to;
            }
            windows.Add((cursor, next));
            cursor = next;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PayPalTransactionDetail>();

        foreach (var window in windows)
        {
            var page = 1;
            while (true)
            {
                var currentPage = page;
                var response = await CallPayPalAsync(
                    () => _paypal.SearchTransactionsPageAsync(
                        window.From,
                        window.To,
                        currentPage,
                        500,
                        cancellationToken));

                if (response.TransactionDetails is not null)
                {
                    foreach (var detail in response.TransactionDetails)
                    {
                        var info = detail.TransactionInfo;
                        if (info is null) continue;
                        var key = string.Join(
                            "|",
                            info.TransactionId,
                            info.PayPalReferenceId,
                            info.TransactionEventCode,
                            info.TransactionInitiationDate,
                            info.TransactionStatus,
                            info.TransactionAmount?.CurrencyCode,
                            info.TransactionAmount?.Value,
                            info.InvoiceId,
                            info.CustomField);
                        if (seen.Add(key))
                        {
                            result.Add(detail);
                        }
                    }
                }

                if (response.TotalPages <= 0 || page >= response.TotalPages ||
                    response.TransactionDetails is null || response.TransactionDetails.Count == 0)
                {
                    break;
                }

                page++;
            }
        }

        return result;
    }

    private async Task<string> RenewAuthorizationAsync(
        OrderPayment payment,
        decimal amount,
        string currency,
        string currentAuthorizationId,
        CancellationToken cancellationToken)
    {
        var request = new PayPalReauthorizeRequest
        {
            Amount = BuildMoney(currency, amount)
        };

        try
        {
            var renewed = await _paypal.ReauthorizeAsync(
                currentAuthorizationId,
                request,
                $"reauthorize-{payment.Id}-{currentAuthorizationId}",
                cancellationToken);

            if (string.IsNullOrWhiteSpace(renewed.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a renewed authorization id.");
            }

            if (string.Equals(renewed.Status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(renewed.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    422,
                    $"PayPal could not renew authorization {currentAuthorizationId} (status {renewed.Status}). " +
                    "Cancel the order and request a new payment from the shopper.");
            }

            payment.UpdateAuthorization(
                renewed.Id!,
                renewed.Status ?? "CREATED",
                ParseDate(renewed.CreateTime),
                ParseDate(renewed.ExpirationTime));
            await _context.SaveChangesAsync(cancellationToken);
            return renewed.Id!;
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                422,
                $"PayPal authorization {currentAuthorizationId} is stale and could not be renewed " +
                $"({ex.PayPalErrorName}: {ex.PayPalMessage}). " +
                "Cancel the order and request a new payment from the shopper.");
        }
        catch (HttpRequestException)
        {
            throw new PaymentOperationException(
                502,
                "PayPal could not be reached while renewing the authorization. Please retry.");
        }
    }

    private async Task<PayPalCapture?> TryGetCaptureFromOrderAsync(
        string? payPalOrderId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payPalOrderId)) return null;

        try
        {
            var order = await _paypal.GetOrderAsync(payPalOrderId!, cancellationToken);
            return order.PurchaseUnits?
                .SelectMany(u => u.Payments?.Captures ?? new List<PayPalCapture>())
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id));
        }
        catch (PayPalApiException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private static void ApplyCaptureResult(
        Order order,
        OrderPayment payment,
        PayPalCapture capture,
        decimal fallbackAmount)
    {
        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a capture id.");
        }

        var status = capture.Status ?? "UNKNOWN";
        var capturedAmount = ParseMoney(capture.Amount?.Value) ?? fallbackAmount;
        var fee = ParseMoney(capture.SellerReceivableBreakdown?.PayPalFee?.Value);
        var net = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value);

        if (string.Equals(status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            payment.MarkCaptured(capture.Id!, status, capturedAmount, fee, net);
            order.MarkFulfilled();
        }
        else
        {
            payment.RecordCapture(capture.Id!, status, capturedAmount, fee, net);
        }
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<OrderPayment?> GetPaymentAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
    }

    private async Task<List<PaymentRefund>> GetRefundsAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.PaymentRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    private OrderDto BuildOrderDto(Order order, OrderPayment? payment, List<PaymentRefund> refunds)
    {
        var currency = payment?.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            currency = _options.EffectiveCurrency;
        }

        var refundedAmount = payment?.RefundedAmount ?? 0m;
        var activeRefundsTotal = SumActiveRefunds(refunds);
        if (activeRefundsTotal > refundedAmount)
        {
            refundedAmount = activeRefundsTotal;
        }

        var captured = payment?.CapturedAmount;
        decimal? remainingRefundable = captured.HasValue && captured.Value > 0
            ? Math.Max(0m, captured.Value - refundedAmount)
            : null;

        var dto = new OrderDto
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            OrderDate = order.OrderDate,
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = currency,
            Payment = new PaymentInfoDto
            {
                Status = payment?.Status.ToString() ?? PaymentStatus.AwaitingPayment.ToString(),
                Currency = currency,
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                AuthorizationStatus = payment?.AuthorizationStatus,
                AuthorizationCreatedAt = payment?.AuthorizationCreatedAt,
                AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
                AuthorizedAmount = payment?.AuthorizedAmount,
                CaptureId = payment?.CaptureId,
                CaptureStatus = payment?.CaptureStatus,
                CapturedAmount = payment?.CapturedAmount,
                PayPalFee = payment?.PayPalFee,
                NetAmount = payment?.NetAmount,
                RefundedAmount = refundedAmount,
                RemainingRefundableAmount = remainingRefundable,
                CardBrand = payment?.CardBrand,
                CardLast4 = payment?.CardLast4,
                SavedPaymentMethodId = payment?.SavedPaymentMethodId,
                Refunds = refunds
                    .OrderBy(r => r.CreatedAt)
                    .Select(r => new RefundInfoDto
                    {
                        RefundId = r.PayPalRefundId,
                        IdempotencyKey = r.IdempotencyKey,
                        Amount = r.Amount,
                        Currency = r.Currency,
                        Status = r.Status,
                        PayPalFee = r.PayPalFee,
                        NetAmount = r.NetAmount,
                        CreatedAt = r.CreatedAt
                    })
                    .ToList()
            }
        };

        foreach (var item in order.OrderItems)
        {
            dto.Items.Add(new OrderItemDto
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                PictureUri = item.ItemOrdered.PictureUri,
                UnitPrice = item.UnitPrice,
                Quantity = item.Units,
                LineTotal = decimal.Round(item.UnitPrice * item.Units, 2, MidpointRounding.AwayFromZero)
            });
        }

        return dto;
    }

    private static RefundResultDto BuildRefundResult(
        PaymentRefund refund,
        Order order,
        OrderPayment payment,
        List<PaymentRefund> allRefunds)
    {
        var captured = payment.CapturedAmount ?? 0m;
        var totalRefunded = SumActiveRefunds(allRefunds);
        return new RefundResultDto
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            CaptureId = payment.CaptureId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            PayPalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount,
            TotalRefundedAmount = totalRefunded,
            RemainingRefundableAmount = Math.Max(0m, captured - totalRefunded),
            OrderStatus = order.Status.ToString(),
            PaymentStatus = payment.Status.ToString()
        };
    }

    private static ReconciliationOrderDto MapReconciliationOrder(
        Order order,
        OrderPayment? payment,
        List<string> matchedTransactionIds)
    {
        return new ReconciliationOrderDto
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            OrderDate = order.OrderDate,
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = payment?.Currency,
            PaymentStatus = payment?.Status.ToString(),
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            CaptureId = payment?.CaptureId,
            CapturedAmount = payment?.CapturedAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m,
            MatchedTransactionIds = matchedTransactionIds
        };
    }

    private static SavedPaymentMethodDto MapSavedPaymentMethod(SavedPaymentMethod entity)
    {
        return new SavedPaymentMethodDto
        {
            PaymentMethodId = entity.Id,
            Brand = entity.Brand,
            Last4 = entity.Last4,
            Expiry = entity.Expiry,
            Label = $"{entity.Brand ?? "Card"} ending in {entity.Last4 ?? "****"}",
            CreatedAt = entity.CreatedAt
        };
    }

    private CardDetailsRequest ResolveCardForSave(SavePaymentMethodRequest? request)
    {
        if (request is null)
        {
            throw new PaymentOperationException(400, "Card details are required.");
        }

        if (request.Card is not null && !string.IsNullOrWhiteSpace(request.Card.Number))
        {
            return request.Card;
        }

        if (!string.IsNullOrWhiteSpace(request.Number))
        {
            return new CardDetailsRequest
            {
                Name = request.Name,
                Number = request.Number,
                Expiry = request.Expiry,
                SecurityCode = request.SecurityCode,
                Cvv = request.Cvv,
                ExpMonth = request.ExpMonth,
                ExpYear = request.ExpYear,
                BillingAddress = request.BillingAddress
            };
        }

        throw new PaymentOperationException(400, "Card details are required.");
    }

    private static (PayPalCardRequest Request, string Number) ValidateCard(CardDetailsRequest card)
    {
        var name = card.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(400, "Cardholder name is required.");
        }

        var rawNumber = card.Number?.Trim() ?? string.Empty;
        if (rawNumber.Length == 0 || rawNumber.Any(c => !char.IsDigit(c) && c != ' ' && c != '-'))
        {
            throw new PaymentOperationException(400, "Card number must contain only digits, spaces or hyphens.");
        }

        var number = new string(rawNumber.Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        }

        var expiry = card.Expiry?.Trim();
        if (string.IsNullOrWhiteSpace(expiry) && card.ExpMonth.HasValue && card.ExpYear.HasValue)
        {
            if (card.ExpMonth.Value < 1 || card.ExpMonth.Value > 12 ||
                card.ExpYear.Value < 2000 || card.ExpYear.Value > 2100)
            {
                throw new PaymentOperationException(400, "Card expiry month or year is invalid.");
            }

            expiry = $"{card.ExpYear.Value:D4}-{card.ExpMonth.Value:D2}";
        }

        if (string.IsNullOrWhiteSpace(expiry) || !ExpiryRegex.IsMatch(expiry))
        {
            throw new PaymentOperationException(400, "Card expiry must be in YYYY-MM format.");
        }

        var expiryParts = expiry.Split('-');
        var expiryYear = int.Parse(expiryParts[0], CultureInfo.InvariantCulture);
        var expiryMonth = int.Parse(expiryParts[1], CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        if (expiryYear < now.Year || (expiryYear == now.Year && expiryMonth < now.Month))
        {
            throw new PaymentOperationException(400, "Card expiry is in the past.");
        }

        var securityCode = (card.SecurityCode ?? card.Cvv)?.Trim();
        if (string.IsNullOrWhiteSpace(securityCode) ||
            securityCode.Length < 3 || securityCode.Length > 4 ||
            securityCode.Any(c => !char.IsDigit(c)))
        {
            throw new PaymentOperationException(400, "Card security code must be 3 or 4 digits.");
        }

        PayPalBillingAddress? billingAddress = null;
        if (card.BillingAddress is not null)
        {
            if (string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode))
            {
                throw new PaymentOperationException(400, "Billing address countryCode is required.");
            }

            billingAddress = new PayPalBillingAddress
            {
                AddressLine1 = card.BillingAddress.AddressLine1,
                AddressLine2 = card.BillingAddress.AddressLine2,
                AdminArea1 = card.BillingAddress.AdminArea1,
                AdminArea2 = card.BillingAddress.AdminArea2,
                PostalCode = card.BillingAddress.PostalCode,
                CountryCode = card.BillingAddress.CountryCode.Trim().ToUpperInvariant()
            };
        }

        var request = new PayPalCardRequest
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = billingAddress
        };

        return (request, number);
    }

    private static PayPalAuthorization? FindAuthorization(PayPalOrderResponse order)
    {
        return order.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? new List<PayPalAuthorization>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
    }

    private static bool IsStaleAuthorizationError(PayPalApiException ex)
    {
        var combined = string.Join(
            " ",
            new[] { ex.PayPalErrorName, ex.PayPalMessage }
                .Concat(ex.Issues));
        return combined.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("STALE", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("HONOR", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("REAUTHORIZ", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTerminalFailedCaptureStatus(string? status)
    {
        return string.Equals(status, "DECLINED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCapturedOrRefundedStatus(string? status)
    {
        return string.Equals(status, "COMPLETED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "PARTIALLY_REFUNDED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "REFUNDED", StringComparison.OrdinalIgnoreCase);
    }

    private static decimal SumActiveRefunds(IEnumerable<PaymentRefund> refunds)
    {
        return refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);
    }

    private static PayPalMoney BuildMoney(string currency, decimal amount)
    {
        return new PayPalMoney
        {
            CurrencyCode = currency,
            Value = FormatAmount(amount, currency)
        };
    }

    private static string FormatAmount(decimal amount, string currency)
    {
        var decimals = GetCurrencyDecimals(currency);
        var rounded = decimal.Round(amount, decimals, MidpointRounding.AwayFromZero);
        return rounded.ToString(decimals == 0 ? "0" : "0." + new string('0', decimals), CultureInfo.InvariantCulture);
    }

    private static int GetCurrencyDecimals(string currency)
    {
        var code = (currency ?? string.Empty).ToUpperInvariant();
        return code switch
        {
            "BIF" or "CLP" or "DJF" or "GNF" or "JPY" or "KMF" or "KRW" or "MGA" or
            "PYG" or "RWF" or "UGX" or "VND" or "VUV" or "XAF" or "XOF" or "XPF" => 0,
            "BHD" or "IQD" or "JOD" or "KWD" or "LYD" or "OMR" or "TND" => 3,
            _ => 2
        };
    }

    private static decimal? ParseMoney(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var result)
            ? result
            : null;
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static string BuildMerchantCustomerId(string ownerId)
    {
        return "eshop-" + Sha256Hex(ownerId)[..32];
    }

    private static string Sha256Hex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static PaymentOperationException Translate(PayPalApiException ex)
    {
        var combined = string.Join(
            " ",
            new[] { ex.PayPalErrorName, ex.PayPalMessage }.Concat(ex.Issues));

        if (combined.Contains("PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("PAYER_ACTION", StringComparison.OrdinalIgnoreCase))
        {
            return new PaymentOperationException(
                422,
                "PayPal requires shopper approval in a browser (payer action) for this card. " +
                "Browser approval is not supported by this API.");
        }

        var statusCode = ex.StatusCode switch
        {
            HttpStatusCode.Conflict => 409,
            HttpStatusCode.BadRequest => 422,
            HttpStatusCode.UnprocessableEntity => 422,
            _ => 502
        };

        return new PaymentOperationException(statusCode, $"PayPal payment error: {ex.Message}");
    }

    private static async Task<T> CallPayPalAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (PayPalApiException ex)
        {
            throw Translate(ex);
        }
        catch (HttpRequestException)
        {
            throw new PaymentOperationException(502, "PayPal could not be reached. Please retry.");
        }
        catch (TaskCanceledException)
        {
            throw new PaymentOperationException(504, "The PayPal request timed out. Please retry.");
        }
    }

    private static async Task<T> WithLockAsync<T>(string key, Func<Task<T>> action)
    {
        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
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
