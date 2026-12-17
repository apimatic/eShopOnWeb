using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class OrderPaymentService
{
    private static readonly TimeSpan AuthorizationHonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalPaymentGateway _gateway;
    private readonly PaymentOperationGate _gate;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(
        CatalogContext db,
        IUriComposer uriComposer,
        PayPalPaymentGateway gateway,
        PaymentOperationGate gate,
        ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _uriComposer = uriComposer;
        _gateway = gateway;
        _gate = gate;
        _logger = logger;
    }

    public async Task<OrderResponse> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken)
    {
        if (request.Items is null || request.Items.Count == 0)
        {
            throw PaymentApiException.BadRequest("At least one order item is required.");
        }

        foreach (var item in request.Items)
        {
            if (item.ResolvedCatalogItemId <= 0)
            {
                throw PaymentApiException.BadRequest("Each order item must carry a valid catalogItemId.");
            }
            if (item.ResolvedQuantity <= 0)
            {
                throw PaymentApiException.BadRequest("Each order item must carry a positive quantity.");
            }
        }

        var catalogIds = request.Items.Select(i => i.ResolvedCatalogItemId).Distinct().ToList();
        var catalogItems = await _db.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var catalogById = catalogItems.ToDictionary(c => c.Id);

        var orderItems = new List<OrderItem>();
        foreach (var requestedItem in request.Items)
        {
            var catalogItemId = requestedItem.ResolvedCatalogItemId;
            if (!catalogById.TryGetValue(catalogItemId, out var catalogItem))
            {
                throw PaymentApiException.BadRequest($"Catalog item {catalogItemId} was not found.");
            }

            var pictureUri = _uriComposer.ComposePicUri(catalogItem.PictureUri);
            if (string.IsNullOrWhiteSpace(pictureUri))
            {
                pictureUri = "images/products/placeholder.png";
            }

            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requestedItem.ResolvedQuantity));
        }

        var shipping = request.ShippingAddress is null
            ? new Address("1 Main St", "San Jose", "CA", "US", "95131")
            : new Address(
                string.IsNullOrWhiteSpace(request.ShippingAddress.Street) ? "1 Main St" : request.ShippingAddress.Street,
                string.IsNullOrWhiteSpace(request.ShippingAddress.City) ? "San Jose" : request.ShippingAddress.City,
                string.IsNullOrWhiteSpace(request.ShippingAddress.State) ? "CA" : request.ShippingAddress.State,
                string.IsNullOrWhiteSpace(request.ShippingAddress.Country) ? "US" : request.ShippingAddress.Country,
                string.IsNullOrWhiteSpace(request.ShippingAddress.ZipCode) ? "95131" : request.ShippingAddress.ZipCode);

        var order = new Order(buyerId, shipping, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for buyer {BuyerId} with total {Total} {Currency}.",
            order.Id, buyerId, order.Total(), _gateway.Currency);

        return MapOrder(order, Array.Empty<OrderRefund>());
    }

    public async Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = await _db.OrderRefunds
            .Where(r => orderIds.Contains(r.OrderId))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => (IReadOnlyList<OrderRefund>)g.ToList());

        var response = new MyOrdersResponse();
        foreach (var order in orders)
        {
            refundsByOrder.TryGetValue(order.Id, out var orderRefunds);
            response.Orders.Add(MapOrder(order, orderRefunds ?? Array.Empty<OrderRefund>()));
        }
        return response;
    }

    public async Task<OrderResponse> PayAsync(
        string buyerId,
        int orderId,
        PayOrderRequest request,
        CancellationToken cancellationToken)
    {
        using var gate = await _gate.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw PaymentApiException.NotFound($"Order {orderId} was not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Captured
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            return await MapSingleOrderAsync(order, cancellationToken);
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw PaymentApiException.Conflict($"Order {orderId} has been cancelled and can no longer be paid.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Unknown)
        {
            throw PaymentApiException.Conflict($"The payment outcome for order {orderId} is unknown and must be reconciled before retrying.");
        }

        var cardSource = await ResolveCardSourceAsync(buyerId, request, cancellationToken);
        var claimId = $"pay:{orderId}";
        if (!await TryClaimAsync(claimId, "pay", cancellationToken))
        {
            var refreshed = await LoadOrderAsync(orderId, cancellationToken);
            if (refreshed is not null && refreshed.PaymentStatus is OrderPaymentStatus.Authorized or OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
            {
                return await MapSingleOrderAsync(refreshed, cancellationToken);
            }
            throw PaymentApiException.Conflict($"A payment for order {orderId} is already in progress or its outcome is being reconciled.");
        }

        var amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (amount <= 0m)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw PaymentApiException.BadRequest("Order total must be greater than zero.");
        }

        var currency = _gateway.Currency;
        var attemptId = Guid.NewGuid().ToString("N");
        var createRequestId = $"pay-create-{orderId}-{attemptId}";
        var authorizeRequestId = $"pay-auth-{orderId}-{attemptId}";

        try
        {
            PayPalOrderInfo created;
            try
            {
                created = await _gateway.CreateOrderAsync(orderId, order.PaymentReference, amount, currency, cardSource, createRequestId, cancellationToken);
            }
            catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
            {
                created = await _gateway.CreateOrderAsync(orderId, order.PaymentReference, amount, currency, cardSource, createRequestId, cancellationToken);
            }

            var payPalOrderId = created.PayPalOrderId ?? throw new PayPalOperationException("PayPal did not return an order id.", isUnknownOutcome: true);
            order.SetPayPalOrderId(payPalOrderId);
            await _db.SaveChangesAsync(cancellationToken);

            PayPalOrderInfo authorization;
            if (!string.IsNullOrWhiteSpace(created.AuthorizationId))
            {
                authorization = created;
            }
            else
            {
                try
                {
                    authorization = await _gateway.AuthorizeOrderAsync(payPalOrderId, authorizeRequestId, null, cancellationToken);
                }
                catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
                {
                    authorization = await SettleAuthorizationAsync(order, payPalOrderId, authorizeRequestId, cancellationToken);
                }
            }

            if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
            {
                throw new PayPalOperationException("PayPal did not return an authorization id for the order.", isUnknownOutcome: true);
            }

            if (IsFailedAuthorizationStatus(authorization.AuthorizationStatus))
            {
                await ReleaseClaimAsync(claimId, cancellationToken);
                order.SetPaymentFailureReason($"PayPal authorization status: {authorization.AuthorizationStatus}");
                await _db.SaveChangesAsync(cancellationToken);
                throw PaymentApiException.Unprocessable($"Payment authorization for order {orderId} was not approved (status {authorization.AuthorizationStatus}).");
            }

            var now = DateTimeOffset.UtcNow;
            order.SetPaymentAuthorized(
                payPalOrderId,
                authorization.AuthorizationId!,
                authorization.AuthorizationStatus,
                now,
                authorization.AuthorizationExpiresAt,
                authorization.Currency ?? currency,
                request.PaymentMethodId);
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Authorized order {OrderId} with PayPal order {PayPalOrderId} and authorization {AuthorizationId} for {Amount} {Currency}.",
                orderId, payPalOrderId, authorization.AuthorizationId, amount, currency);

            return await MapSingleOrderAsync(order, cancellationToken);
        }
        catch (PaymentApiException)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw;
        }
        catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(claimId, cancellationToken);
            _logger.LogWarning(ex, "PayPal authorization outcome unknown for order {OrderId}.", orderId);
            throw new PaymentApiException((int)HttpStatusCode.BadGateway,
                $"PayPal did not confirm the payment outcome for order {orderId}. Retry or reconcile before acting again.",
                ex.DebugId);
        }
        catch (PayPalOperationException ex)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            if (ex.RequiresBrowserApproval)
            {
                throw PaymentApiException.Unprocessable(ex.Message, ex.DebugId);
            }
            throw MapProviderException(ex, orderId);
        }
    }

    public async Task<OrderResponse> FulfilAsync(int orderId, CancellationToken cancellationToken)
    {
        using var gate = await _gate.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw PaymentApiException.NotFound($"Order {orderId} was not found.");
        }

        if (order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled)
        {
            return await MapSingleOrderAsync(order, cancellationToken);
        }

        if (order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled || order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw PaymentApiException.Conflict($"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw PaymentApiException.Conflict($"Order {orderId} is not in an authorized state and cannot be fulfilled.");
        }

        var claimId = $"fulfil:{orderId}";
        if (!await TryClaimAsync(claimId, "fulfil", cancellationToken))
        {
            var refreshed = await LoadOrderAsync(orderId, cancellationToken);
            if (refreshed is not null && refreshed.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled)
            {
                return await MapSingleOrderAsync(refreshed, cancellationToken);
            }
            throw PaymentApiException.Conflict($"Fulfilment for order {orderId} is already in progress or its outcome is being reconciled.");
        }

        var amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var currency = order.PaymentCurrency ?? _gateway.Currency;
        var now = DateTimeOffset.UtcNow;
        var renewed = false;

        try
        {
            if (IsAuthorizationStale(order, now))
            {
                await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
                renewed = true;
            }

            PayPalCaptureResult capture;
            try
            {
                capture = await _gateway.CaptureAsync(order.AuthorizationId!, orderId, order.PaymentReference, amount, currency, $"capture-{order.PaymentReference}", cancellationToken);
            }
            catch (PayPalOperationException ex) when (!renewed && IsRenewalCandidate(ex))
            {
                await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
                renewed = true;
                capture = await _gateway.CaptureAsync(order.AuthorizationId!, orderId, order.PaymentReference, amount, currency, $"capture-{order.PaymentReference}", cancellationToken);
            }
            catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
            {
                capture = await SettleCaptureAsync(order, amount, currency, cancellationToken)
                    ?? throw new PaymentApiException((int)HttpStatusCode.BadGateway,
                        $"PayPal did not confirm the capture outcome for order {orderId}. Retry or reconcile before acting again.",
                        ex.DebugId);
            }

            if (string.Equals(capture.CaptureStatus, "DECLINED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(capture.CaptureStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                await ReleaseClaimAsync(claimId, cancellationToken);
                order.SetPaymentFailureReason($"PayPal capture status: {capture.CaptureStatus}");
                await _db.SaveChangesAsync(cancellationToken);
                throw PaymentApiException.Conflict($"PayPal declined or failed the capture for order {orderId} (status {capture.CaptureStatus}).");
            }

            order.SetPaymentFulfilled(
                capture.CaptureId,
                capture.CaptureStatus,
                capture.CapturedAmount,
                capture.PayPalFee,
                capture.NetAmount,
                capture.Currency,
                DateTimeOffset.UtcNow);
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Fulfilled order {OrderId}: captured {CapturedAmount} {Currency}, PayPal fee {Fee}, net {Net}, capture {CaptureId}.",
                orderId, capture.CapturedAmount, capture.Currency, capture.PayPalFee, capture.NetAmount, capture.CaptureId);

            return await MapSingleOrderAsync(order, cancellationToken);
        }
        catch (PaymentApiException)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw;
        }
        catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(claimId, cancellationToken);
            _logger.LogWarning(ex, "PayPal capture outcome unknown for order {OrderId}.", orderId);
            throw new PaymentApiException((int)HttpStatusCode.BadGateway,
                $"PayPal did not confirm the capture outcome for order {orderId}. Retry or reconcile before acting again.",
                ex.DebugId);
        }
        catch (PayPalOperationException ex)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw MapProviderException(ex, orderId);
        }
    }

    public async Task<OrderResponse> CancelAsync(int orderId, CancellationToken cancellationToken)
    {
        using var gate = await _gate.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw PaymentApiException.NotFound($"Order {orderId} was not found.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfillmentStatus == OrderFulfillmentStatus.Cancelled)
        {
            return await MapSingleOrderAsync(order, cancellationToken);
        }

        if (order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled
            || order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            throw PaymentApiException.Conflict($"Order {orderId} has already been fulfilled and cannot be cancelled; use a refund instead.");
        }

        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            order.SetPaymentCancelled(null, DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(cancellationToken);
            return await MapSingleOrderAsync(order, cancellationToken);
        }

        var claimId = $"cancel:{orderId}";
        if (!await TryClaimAsync(claimId, "cancel", cancellationToken))
        {
            var refreshed = await LoadOrderAsync(orderId, cancellationToken);
            if (refreshed is not null && refreshed.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                return await MapSingleOrderAsync(refreshed, cancellationToken);
            }
            throw PaymentApiException.Conflict($"Cancellation for order {orderId} is already in progress or its outcome is being reconciled.");
        }

        try
        {
            string? voidStatus;
            try
            {
                voidStatus = await _gateway.VoidAsync(order.AuthorizationId!, $"void-{order.PaymentReference}", cancellationToken);
            }
            catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
            {
                var settledStatus = await SettleVoidAsync(order.AuthorizationId!, cancellationToken);
                if (settledStatus is null)
                {
                    voidStatus = await _gateway.VoidAsync(order.AuthorizationId!, $"void-{order.PaymentReference}", cancellationToken);
                }
                else
                {
                    voidStatus = settledStatus;
                }
            }

            order.SetPaymentCancelled(voidStatus ?? "VOIDED", DateTimeOffset.UtcNow);
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Cancelled order {OrderId}; voided authorization {AuthorizationId}.", orderId, order.AuthorizationId);
            return await MapSingleOrderAsync(order, cancellationToken);
        }
        catch (PaymentApiException)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw;
        }
        catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(claimId, cancellationToken);
            throw new PaymentApiException((int)HttpStatusCode.BadGateway,
                $"PayPal did not confirm the cancellation outcome for order {orderId}. Retry or reconcile before acting again.",
                ex.DebugId);
        }
        catch (PayPalOperationException ex)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw MapProviderException(ex, orderId);
        }
    }

    public async Task<RefundOrderResponse> RefundAsync(
        string callerId,
        int orderId,
        RefundOrderRequest request,
        string? headerIdempotencyKey,
        CancellationToken cancellationToken)
    {
        var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey!.Trim()
            : headerIdempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw PaymentApiException.BadRequest("A caller-supplied idempotency key is required (Idempotency-Key header or idempotencyKey body field).");
        }

        using var gate = await _gate.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, callerId, StringComparison.Ordinal))
        {
            throw PaymentApiException.NotFound($"Order {orderId} was not found.");
        }

        if (string.IsNullOrWhiteSpace(order.CaptureId)
            || order.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled
            || order.PaymentStatus is OrderPaymentStatus.Authorized or OrderPaymentStatus.Cancelled or OrderPaymentStatus.AwaitingPayment)
        {
            throw PaymentApiException.Conflict($"Order {orderId} has not been fulfilled/captured and cannot be refunded.");
        }

        var existingRefunds = await _db.OrderRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        var existingForKey = existingRefunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existingForKey is not null)
        {
            return MapRefundOrderResponse(order, existingRefunds, existingForKey);
        }

        var capturedAmount = order.CapturedAmount ?? 0m;
        var alreadyRefunded = existingRefunds.Sum(r => r.Amount);
        var remaining = decimal.Round(capturedAmount - alreadyRefunded, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0m)
        {
            throw PaymentApiException.Conflict($"Order {orderId} has already been fully refunded.");
        }

        var amount = request.Amount.HasValue
            ? decimal.Round(request.Amount.Value, 2, MidpointRounding.AwayFromZero)
            : remaining;
        if (amount <= 0m)
        {
            throw PaymentApiException.BadRequest("Refund amount must be greater than zero.");
        }
        if (amount > remaining)
        {
            throw PaymentApiException.BadRequest(
                $"Refund amount {amount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.");
        }

        var claimId = $"refund:{orderId}:{idempotencyKey}";
        if (!await TryClaimAsync(claimId, "refund", cancellationToken))
        {
            var refreshedRefunds = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken);
            var refreshedMatch = refreshedRefunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (refreshedMatch is not null)
            {
                return MapRefundOrderResponse(order, refreshedRefunds, refreshedMatch);
            }
            throw PaymentApiException.Conflict($"A refund for order {orderId} with this idempotency key is already in progress.");
        }

        var currency = order.PaymentCurrency ?? _gateway.Currency;
        var requestId = $"refund-{order.PaymentReference}-{StableHash(idempotencyKey, 24)}";
        try
        {
            PayPalRefundResult refund;
            try
            {
                refund = await _gateway.RefundAsync(order.CaptureId!, orderId, order.PaymentReference, amount, currency, idempotencyKey, requestId, cancellationToken);
            }
            catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
            {
                refund = await _gateway.RefundAsync(order.CaptureId!, orderId, order.PaymentReference, amount, currency, idempotencyKey, requestId, cancellationToken);
            }

            var refundRecord = new OrderRefund(
                orderId,
                refund.RefundId,
                idempotencyKey,
                refund.Amount,
                refund.Currency,
                refund.RefundStatus ?? "COMPLETED",
                request.Reason);
            _db.OrderRefunds.Add(refundRecord);

            var newTotalRefunded = decimal.Round(alreadyRefunded + refund.Amount, 2, MidpointRounding.AwayFromZero);
            order.SetRefundedAmount(newTotalRefunded);
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded order {OrderId}: refund {RefundId} for {Amount} {Currency} under key {IdempotencyKey}.",
                orderId, refund.RefundId, refund.Amount, refund.Currency, idempotencyKey);

            existingRefunds.Add(refundRecord);
            return MapRefundOrderResponse(order, existingRefunds, refundRecord);
        }
        catch (PaymentApiException)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw;
        }
        catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(claimId, cancellationToken);
            throw new PaymentApiException((int)HttpStatusCode.BadGateway,
                $"PayPal did not confirm the refund outcome for order {orderId}. Retry with the same idempotency key or reconcile before acting again.",
                ex.DebugId);
        }
        catch (PayPalOperationException ex)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw MapProviderException(ex, orderId);
        }
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<OrderResponse> MapSingleOrderAsync(Order order, CancellationToken cancellationToken)
    {
        var refunds = await _db.OrderRefunds
            .Where(r => r.OrderId == order.Id)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
        return MapOrder(order, refunds);
    }

    private OrderResponse MapOrder(Order order, IReadOnlyList<OrderRefund> refunds)
    {
        var currency = order.PaymentCurrency ?? _gateway.Currency;
        var captured = order.CapturedAmount ?? 0m;
        var remaining = Math.Max(0m, captured - order.RefundedAmount);

        var response = new OrderResponse
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfillmentStatus = order.FulfillmentStatus.ToString(),
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = currency,
            Items = order.OrderItems.Select(i => new OrderItemResponse
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units,
                LineTotal = i.UnitPrice * i.Units
            }).ToList(),
            Payment = new PaymentStateResponse
            {
                Status = order.PaymentStatus.ToString(),
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                AuthorizationStatus = order.AuthorizationStatus,
                AuthorizedAt = order.AuthorizedAt,
                AuthorizationExpiresAt = order.AuthorizationExpiresAt,
                CaptureId = order.CaptureId,
                CaptureStatus = order.CaptureStatus,
                CapturedAmount = order.CapturedAmount,
                PayPalFee = order.PayPalFee,
                NetAmount = order.NetAmount,
                CapturedAt = order.CapturedAt,
                RefundedAmount = order.RefundedAmount,
                RemainingRefundableAmount = remaining,
                PaymentMethodId = order.UsedPaymentMethodId,
                FailureReason = order.PaymentFailureReason
            },
            Refunds = refunds.Select(r => new RefundResponse
            {
                RefundId = r.PayPalRefundId,
                OrderId = r.OrderId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                Reason = r.Reason,
                CreatedAt = r.CreatedAt
            }).ToList()
        };

        return response;
    }

    private RefundOrderResponse MapRefundOrderResponse(Order order, IReadOnlyList<OrderRefund> allRefunds, OrderRefund refund)
    {
        var captured = order.CapturedAmount ?? 0m;
        var totalRefunded = allRefunds.Sum(r => r.Amount);
        return new RefundOrderResponse
        {
            RefundId = refund.PayPalRefundId,
            OrderId = refund.OrderId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Reason = refund.Reason,
            CreatedAt = refund.CreatedAt,
            TotalRefunded = decimal.Round(totalRefunded, 2, MidpointRounding.AwayFromZero),
            RemainingRefundable = Math.Max(0m, decimal.Round(captured - totalRefunded, 2, MidpointRounding.AwayFromZero))
        };
    }

    private async Task<PayPalCardSource> ResolveCardSourceAsync(string buyerId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        if (request.PaymentMethodId.HasValue)
        {
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                p => p.Id == request.PaymentMethodId.Value && p.OwnerId == buyerId,
                cancellationToken);
            if (saved is null)
            {
                throw PaymentApiException.NotFound("The requested saved payment method was not found for this shopper.");
            }
            return new PayPalCardSource(null, saved.PayPalTokenId);
        }

        var card = request.Card;
        var details = new PayPalCardDetails(
            card?.ResolvedNumber ?? request.CardNumber ?? request.Number ?? string.Empty,
            card?.ResolvedExpiry ?? request.Expiry ?? request.ExpiryDate ?? string.Empty,
            card?.ResolvedSecurityCode ?? request.SecurityCode ?? request.Cvv ?? request.Cvc ?? string.Empty,
            card?.ResolvedName ?? request.CardholderName ?? request.Name,
            ToBillingAddress(card?.BillingAddress ?? request.BillingAddress));

        if (string.IsNullOrWhiteSpace(details.Number)
            || string.IsNullOrWhiteSpace(details.Expiry)
            || string.IsNullOrWhiteSpace(details.SecurityCode))
        {
            throw PaymentApiException.BadRequest("Provide card details (number, expiry, securityCode) or a saved paymentMethodId.");
        }

        return new PayPalCardSource(details, null);
    }

    public static PayPalBillingAddress? ToBillingAddress(BillingAddressRequest? address)
    {
        if (address is null)
        {
            return null;
        }
        return new PayPalBillingAddress(
            address.AddressLine1,
            address.AddressLine2,
            address.City,
            address.State,
            address.PostalCode,
            address.CountryCode);
    }

    private async Task<PayPalOrderInfo> SettleAuthorizationAsync(
        Order order,
        string payPalOrderId,
        string authorizeRequestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = await _gateway.GetOrderAsync(payPalOrderId, cancellationToken);
            if (!string.IsNullOrWhiteSpace(info.AuthorizationId))
            {
                return info;
            }
        }
        catch (PayPalOperationException ex)
        {
            _logger.LogWarning(ex, "Could not read PayPal order {PayPalOrderId} to settle unknown authorization.", payPalOrderId);
        }

        var retried = await _gateway.AuthorizeOrderAsync(payPalOrderId, authorizeRequestId, null, cancellationToken);
        if (string.IsNullOrWhiteSpace(retried.AuthorizationId))
        {
            throw new PayPalOperationException("PayPal did not confirm the authorization outcome.", isUnknownOutcome: true);
        }
        return retried;
    }

    private async Task RenewAuthorizationAsync(Order order, decimal amount, string currency, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw PaymentApiException.Conflict($"Order {order.Id} has no PayPal authorization to renew.");
        }

        try
        {
            var renewed = await _gateway.ReauthorizeAsync(
                order.AuthorizationId!,
                amount,
                currency,
                $"reauthorize-{order.PaymentReference}",
                cancellationToken);

            order.SetAuthorizationRenewed(
                renewed.AuthorizationId ?? order.AuthorizationId!,
                renewed.AuthorizationStatus,
                DateTimeOffset.UtcNow,
                renewed.ExpiresAt);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Renewed stale PayPal authorization for order {OrderId} to {AuthorizationId}.",
                order.Id, order.AuthorizationId);
        }
        catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
        {
            var current = await _gateway.GetAuthorizationAsync(order.AuthorizationId!, cancellationToken);
            if (!string.IsNullOrWhiteSpace(current.AuthorizationId) && !IsFailedAuthorizationStatus(current.AuthorizationStatus))
            {
                order.SetAuthorizationRenewed(
                    current.AuthorizationId!,
                    current.AuthorizationStatus,
                    DateTimeOffset.UtcNow,
                    current.ExpiresAt);
                await _db.SaveChangesAsync(cancellationToken);
                return;
            }
            throw;
        }
        catch (PayPalOperationException ex)
        {
            _logger.LogWarning(ex, "Stale authorization {AuthorizationId} for order {OrderId} could not be renewed.",
                order.AuthorizationId, order.Id);
            throw PaymentApiException.Conflict(
                $"The PayPal authorization for order {order.Id} is stale and could no longer be renewed ({ex.Message}). " +
                "The shopper must authorize the payment again or a new payment must be collected before this order can be fulfilled.",
                ex.DebugId);
        }
    }

    private async Task<PayPalCaptureResult?> SettleCaptureAsync(
        Order order,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            return null;
        }

        try
        {
            var info = await _gateway.GetOrderAsync(order.PayPalOrderId!, cancellationToken);
            if (!string.IsNullOrWhiteSpace(info.CaptureId)
                && !string.Equals(info.CaptureStatus, "DECLINED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(info.CaptureStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                var captured = info.CapturedAmount ?? amount;
                var fee = info.PayPalFee ?? 0m;
                return new PayPalCaptureResult(
                    info.CaptureId!,
                    info.CaptureStatus,
                    captured,
                    fee,
                    info.NetAmount ?? (captured - fee),
                    info.Currency ?? currency);
            }
        }
        catch (PayPalOperationException ex)
        {
            _logger.LogWarning(ex, "Could not read PayPal order {PayPalOrderId} to settle unknown capture.", order.PayPalOrderId);
        }

        return null;
    }

    private async Task<string?> SettleVoidAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            var current = await _gateway.GetAuthorizationAsync(authorizationId, cancellationToken);
            if (string.Equals(current.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                return current.AuthorizationStatus;
            }
        }
        catch (PayPalOperationException ex)
        {
            _logger.LogWarning(ex, "Could not read PayPal authorization {AuthorizationId} to settle unknown void.", authorizationId);
        }
        return null;
    }

    private static bool IsAuthorizationStale(Order order, DateTimeOffset now)
    {
        if (order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= now)
        {
            return true;
        }
        if (order.AuthorizedAt.HasValue && now - order.AuthorizedAt.Value >= AuthorizationHonorPeriod)
        {
            return true;
        }
        return false;
    }

    private static bool IsRenewalCandidate(PayPalOperationException ex)
    {
        if (ex.ProviderStatusCode is null)
        {
            return false;
        }
        var code = (int)ex.ProviderStatusCode.Value;
        if (code is not (400 or 409 or 422))
        {
            return false;
        }
        var text = $"{ex.ProviderErrorName} {ex.ProviderErrorCode} {ex.Message}";
        return text.Contains("AUTHORIZATION", StringComparison.OrdinalIgnoreCase)
            || text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFailedAuthorizationStatus(string? status)
    {
        return string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static PaymentApiException MapProviderException(PayPalOperationException ex, int orderId)
    {
        if (ex.RequiresBrowserApproval)
        {
            return PaymentApiException.Unprocessable(ex.Message, ex.DebugId);
        }

        if (ex.ProviderStatusCode is { } providerStatus)
        {
            var code = (int)providerStatus;
            if (code is 400 or 404 or 409 or 422)
            {
                return new PaymentApiException(code, ex.Message, ex.DebugId);
            }
            if (code is 401 or 403 or 429)
            {
                return new PaymentApiException((int)HttpStatusCode.BadGateway,
                    "PayPal is unavailable or rejected the merchant credentials. Try again later.",
                    ex.DebugId);
            }
            if (code >= 500)
            {
                return new PaymentApiException((int)HttpStatusCode.BadGateway,
                    $"PayPal is temporarily unavailable while processing order {orderId}.",
                    ex.DebugId);
            }
        }

        return new PaymentApiException((int)HttpStatusCode.BadGateway,
            $"PayPal could not process the request for order {orderId}.",
            ex.DebugId);
    }

    private async Task<bool> TryClaimAsync(string claimId, string operation, CancellationToken cancellationToken)
    {
        var claim = new PaymentOperationClaim(claimId, operation, "InProgress", DateTimeOffset.UtcNow);
        _db.PaymentOperationClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task CompleteClaimAsync(string claimId, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            claim.Status = "Completed";
            claim.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task MarkClaimUnknownAsync(string claimId, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            claim.Status = "Unknown";
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ReleaseClaimAsync(string claimId, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            _db.PaymentOperationClaims.Remove(claim);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private static string StableHash(string value, int length)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return hex[..Math.Min(length, hex.Length)];
    }
}
