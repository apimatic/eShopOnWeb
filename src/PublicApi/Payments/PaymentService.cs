using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _db;
    private readonly PayPalApiClient _payPal;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalApiClient payPal, TimeProvider timeProvider, ILogger<PaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<CreateOrderResponse> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken)
    {
        var itemRequests = ResolveOrderItemRequests(request);
        if (itemRequests.Count == 0)
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "At least one catalog item with a positive quantity is required.");
        }

        var quantities = new Dictionary<int, int>();
        foreach (var item in itemRequests)
        {
            var catalogItemId = item.CatalogItemId ?? item.ProductId ?? item.ItemId ?? item.Id ?? 0;
            var quantity = item.Quantity ?? item.Units ?? item.Qty ?? 0;
            if (catalogItemId <= 0)
            {
                throw new PaymentOperationException(HttpStatusCode.BadRequest, "Each order item must include a valid catalogItemId.");
            }

            if (quantity <= 0)
            {
                throw new PaymentOperationException(HttpStatusCode.BadRequest, "Each order item must include a positive quantity.");
            }

            quantities[catalogItemId] = quantities.TryGetValue(catalogItemId, out var existing)
                ? existing + quantity
                : quantity;
        }

        var catalogIds = quantities.Keys.ToList();
        var catalogItems = await _db.CatalogItems
            .Where(item => catalogIds.Contains(item.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var missing = catalogIds.Where(id => catalogItems.All(item => item.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(
                HttpStatusCode.BadRequest,
                $"Unknown catalog item id(s): {string.Join(", ", missing)}.");
        }

        var catalogById = catalogItems.ToDictionary(item => item.Id);
        var orderItems = new List<OrderItem>();
        foreach (var entry in quantities)
        {
            var catalogItem = catalogById[entry.Key];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : catalogItem.PictureUri;
            orderItems.Add(new OrderItem(
                new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri),
                catalogItem.Price,
                entry.Value));
        }

        var shippingRequest = request.ShipToAddress ?? request.ShippingAddress;
        var shipToAddress = BuildShippingAddress(shippingRequest);
        var order = new Order(buyerId, shipToAddress, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var currency = _payPal.Currency;
        var total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var payment = new Payment(order.Id, currency, total);
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Created order {OrderId} for buyer {BuyerId} with total {Total} {Currency}", order.Id, buyerId, total, currency);

        return new CreateOrderResponse(request.CorrelationId())
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            Total = total,
            Currency = currency,
            OrderDate = order.OrderDate,
            Items = MapOrderItems(order)
        };
    }

    public async Task<PayOrderResponse> PayOrderAsync(PayOrderRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.BuyerId))
        {
            throw new PaymentOperationException(HttpStatusCode.Unauthorized, "The caller identity is missing.");
        }

        var gate = GetOrderLock(request.OrderId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(request.OrderId, cancellationToken).ConfigureAwait(false);
            if (order == null || !string.Equals(order.BuyerId, request.BuyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(HttpStatusCode.NotFound, $"Order {request.OrderId} was not found.");
            }

            var payment = order.Payment;
            if (payment == null)
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} has no payment record.");
            }

            if (order.Status == OrderStatus.Cancelled)
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} is cancelled and cannot be paid.");
            }

            if (payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return BuildPayResponse(order, payment, alreadyAuthorized: true, request.CorrelationId());
            }

            if (payment.Status is PaymentStatus.Voided or PaymentStatus.Failed)
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} payment is {payment.Status} and cannot be authorized.");
            }

            var savedPaymentMethodId = request.PaymentMethodId ?? request.SavedCardId ?? request.SavedPaymentMethodId;
            PayPalCardRequest cardRequest;
            string? fallbackLast4 = null;
            string? fallbackBrand = null;
            int? usedSavedPaymentMethodId = null;

            if (savedPaymentMethodId.HasValue)
            {
                var saved = await _db.SavedPaymentMethods
                    .FirstOrDefaultAsync(method => method.Id == savedPaymentMethodId.Value && method.BuyerId == request.BuyerId, cancellationToken)
                    .ConfigureAwait(false);

                if (saved == null)
                {
                    throw new PaymentOperationException(HttpStatusCode.NotFound, $"Saved payment method {savedPaymentMethodId.Value} was not found.");
                }

                cardRequest = new PayPalCardRequest { VaultId = saved.PayPalPaymentTokenId };
                fallbackLast4 = saved.Last4;
                fallbackBrand = saved.Brand;
                usedSavedPaymentMethodId = saved.Id;
            }
            else
            {
                var cardDetails = request.Card ?? request;
                var normalized = NormalizeCard(cardDetails);
                cardRequest = new PayPalCardRequest
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = normalized.BillingAddress
                };
            }

            if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
            {
                var created = await _payPal.CreateOrderAsync(
                    order.Id,
                    payment.PaymentReference,
                    payment.Amount,
                    $"{payment.PaymentReference}-create",
                    cancellationToken).ConfigureAwait(false);

                payment.SetPayPalOrder(created.Id!);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            PayPalAuthorizeOrderResponse authorizeResponse;
            try
            {
                authorizeResponse = await _payPal.AuthorizeOrderAsync(
                    payment.PayPalOrderId!,
                    cardRequest,
                    $"{payment.PaymentReference}-authorize",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PayPalApiException ex) when (IsPayerActionRequired(ex))
            {
                throw PayerActionRequiredException(order.Id, ex.Message);
            }

            if (IsPayerActionRequired(authorizeResponse))
            {
                throw PayerActionRequiredException(order.Id, null);
            }

            var authorization = authorizeResponse.PurchaseUnits?
                .SelectMany(unit => unit.Payments?.Authorizations ?? new List<PayPalAuthorizationResponse>())
                .FirstOrDefault();

            if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                throw new PaymentOperationException(
                    HttpStatusCode.BadGateway,
                    "PayPal did not return an authorization for the order.",
                    "AUTHORIZATION_MISSING");
            }

            var authorizationStatus = authorization.Status ?? "CREATED";
            if (string.Equals(authorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    HttpStatusCode.UnprocessableEntity,
                    $"PayPal denied the authorization for order {order.Id}.",
                    "AUTHORIZATION_DENIED");
            }

            var cardResponse = authorizeResponse.PaymentSource?.Card;
            payment.RecordAuthorization(
                authorization.Id!,
                authorizationStatus,
                ParseDateTime(authorization.CreateTime) ?? _timeProvider.GetUtcNow(),
                ParseDateTime(authorization.ExpirationTime),
                cardResponse?.Brand ?? fallbackBrand,
                cardResponse?.LastDigits ?? fallbackLast4,
                usedSavedPaymentMethodId);
            order.MarkAuthorized();
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Authorized order {OrderId} with PayPal authorization {AuthorizationId} status {Status}",
                order.Id,
                payment.AuthorizationId,
                payment.AuthorizationStatus);

            return BuildPayResponse(order, payment, alreadyAuthorized: false, request.CorrelationId());
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<FulfilOrderResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken, Guid correlationId)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
            if (order == null)
            {
                throw new PaymentOperationException(HttpStatusCode.NotFound, $"Order {orderId} was not found.");
            }

            var payment = order.Payment;
            if (payment == null || payment.Status == PaymentStatus.AwaitingPayment)
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} has not been authorized and cannot be fulfilled.");
            }

            if (order.Status == OrderStatus.Cancelled || payment.Status == PaymentStatus.Voided)
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} is cancelled and cannot be fulfilled.");
            }

            if (order.Status == OrderStatus.Fulfilled ||
                payment.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return BuildFulfilResponse(order, payment, reauthorized: false, correlationId);
            }

            if (payment.Status != PaymentStatus.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} payment is {payment.Status} and cannot be fulfilled.");
            }

            var reauthorized = await EnsureFreshAuthorizationAsync(order, payment, cancellationToken).ConfigureAwait(false);

            PayPalCaptureResponse captureResponse;
            try
            {
                var captureRequestId = reauthorized
                    ? $"{payment.PaymentReference}-capture-{payment.AuthorizationId}"
                    : $"{payment.PaymentReference}-capture";

                captureResponse = await _payPal.CaptureAuthorizationAsync(
                    payment.AuthorizationId!,
                    payment.Amount,
                    captureRequestId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PayPalApiException ex) when (!reauthorized && IsAuthorizationStaleError(ex))
            {
                reauthorized = await RenewAuthorizationOrThrowAsync(order, payment, cancellationToken).ConfigureAwait(false);
                captureResponse = await _payPal.CaptureAuthorizationAsync(
                    payment.AuthorizationId!,
                    payment.Amount,
                    $"{payment.PaymentReference}-capture-{payment.AuthorizationId}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PayPalApiException ex) when (IsAuthorizationExpiredError(ex))
            {
                throw AuthorizationCannotBeRenewedException(order, payment, ex.Message);
            }

            var captureStatus = captureResponse.Status ?? "UNKNOWN";
            if (!string.Equals(captureStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(captureStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    HttpStatusCode.Conflict,
                    $"PayPal capture for order {order.Id} ended with status {captureStatus}.",
                    "CAPTURE_FAILED");
            }

            var capturedAmount = PayPalApiClient.ParseMoney(captureResponse.Amount?.Value) ?? payment.Amount;
            var grossAmount = PayPalApiClient.ParseMoney(captureResponse.SellerReceivableBreakdown?.GrossAmount?.Value) ?? capturedAmount;
            var fee = PayPalApiClient.ParseMoney(captureResponse.SellerReceivableBreakdown?.PayPalFee?.Value) ?? 0m;
            var netAmount = PayPalApiClient.ParseMoney(captureResponse.SellerReceivableBreakdown?.NetAmount?.Value) ?? (grossAmount - fee);
            var capturedAt = ParseDateTime(captureResponse.CreateTime) ?? _timeProvider.GetUtcNow();

            payment.RecordCapture(captureResponse.Id!, captureStatus, capturedAmount, fee, netAmount, capturedAt);
            order.MarkFulfilled();
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Captured order {OrderId} with PayPal capture {CaptureId} amount {CapturedAmount} fee {Fee} net {Net}",
                order.Id,
                payment.CaptureId,
                payment.CapturedAmount,
                payment.PayPalFee,
                payment.NetAmount);

            return BuildFulfilResponse(order, payment, reauthorized, correlationId);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<CancelOrderResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken, Guid correlationId)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
            if (order == null)
            {
                throw new PaymentOperationException(HttpStatusCode.NotFound, $"Order {orderId} was not found.");
            }

            var payment = order.Payment;
            if (order.Status == OrderStatus.Cancelled)
            {
                return BuildCancelResponse(order, payment, voided: payment?.Status == PaymentStatus.Voided, correlationId);
            }

            if (order.Status == OrderStatus.Fulfilled ||
                payment?.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                throw new PaymentOperationException(
                    HttpStatusCode.Conflict,
                    $"Order {order.Id} is already fulfilled and cannot be cancelled. Use a refund instead.");
            }

            var voided = false;
            if (payment != null && payment.Status == PaymentStatus.Authorized && !string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                try
                {
                    await _payPal.VoidAuthorizationAsync(
                        payment.AuthorizationId!,
                        $"{payment.PaymentReference}-void",
                        cancellationToken).ConfigureAwait(false);
                    payment.RecordVoid();
                    voided = true;
                }
                catch (PayPalApiException ex)
                {
                    var status = await TryGetAuthorizationStatusAsync(payment.AuthorizationId!, cancellationToken).ConfigureAwait(false);
                    if (string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                    {
                        payment.RecordVoid();
                        voided = true;
                    }
                    else
                    {
                        throw new PaymentOperationException(
                            HttpStatusCode.Conflict,
                            $"PayPal could not void authorization {payment.AuthorizationId} for order {order.Id}: {ex.Message}",
                            "VOID_FAILED");
                    }
                }
            }
            else if (payment != null)
            {
                payment.RecordCancelledBeforePayment();
            }

            order.MarkCancelled();
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Cancelled order {OrderId} with payment status {PaymentStatus}", order.Id, payment?.Status);

            return BuildCancelResponse(order, payment, voided, correlationId);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RefundOrderResponse> RefundOrderAsync(RefundOrderRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.BuyerId))
        {
            throw new PaymentOperationException(HttpStatusCode.Unauthorized, "The caller identity is missing.");
        }

        var gate = GetOrderLock(request.OrderId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var order = await LoadOrderAsync(request.OrderId, cancellationToken).ConfigureAwait(false);
            if (order == null || !string.Equals(order.BuyerId, request.BuyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(HttpStatusCode.NotFound, $"Order {request.OrderId} was not found.");
            }

            var payment = order.Payment;
            if (payment == null)
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} has no payment record.");
            }

            var idempotencyKey = FirstNonEmpty(request.IdempotencyKey, request.HeaderIdempotencyKey);
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw new PaymentOperationException(
                    HttpStatusCode.BadRequest,
                    "An idempotency key is required. Supply idempotencyKey in the request body or an Idempotency-Key header.");
            }

            idempotencyKey = idempotencyKey.Trim();
            if (idempotencyKey.Length > 200)
            {
                throw new PaymentOperationException(HttpStatusCode.BadRequest, "The idempotency key must be 200 characters or fewer.");
            }

            var existingRefund = payment.Refunds.FirstOrDefault(
                refund => string.Equals(refund.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existingRefund != null)
            {
                return BuildRefundResponse(order, payment, existingRefund, alreadyProcessed: true, request.CorrelationId());
            }

            if (payment.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded) ||
                string.IsNullOrWhiteSpace(payment.CaptureId) ||
                !payment.CapturedAmount.HasValue)
            {
                throw new PaymentOperationException(
                    HttpStatusCode.Conflict,
                    $"Order {order.Id} has not been fulfilled/captured and cannot be refunded.");
            }

            var remaining = Math.Round(payment.RemainingRefundable(), 2, MidpointRounding.AwayFromZero);
            if (remaining <= 0m)
            {
                throw new PaymentOperationException(HttpStatusCode.Conflict, $"Order {order.Id} has already been fully refunded.");
            }

            var requestedAmount = request.Amount ?? request.RefundAmount;
            decimal refundAmount;
            if (requestedAmount.HasValue)
            {
                if (requestedAmount.Value <= 0m)
                {
                    throw new PaymentOperationException(HttpStatusCode.BadRequest, "The refund amount must be positive.");
                }

                refundAmount = Math.Round(requestedAmount.Value, 2, MidpointRounding.AwayFromZero);
                if (refundAmount <= 0m)
                {
                    throw new PaymentOperationException(HttpStatusCode.BadRequest, "The refund amount must be positive.");
                }

                if (refundAmount > remaining)
                {
                    throw new PaymentOperationException(
                        HttpStatusCode.Conflict,
                        $"Refund amount {refundAmount:0.00} exceeds the remaining refundable amount {remaining:0.00} for order {order.Id}.");
                }
            }
            else
            {
                refundAmount = remaining;
            }

            PayPalRefundResponse refundResponse;
            try
            {
                refundResponse = await _payPal.RefundCaptureAsync(
                    payment.CaptureId!,
                    refundAmount,
                    payment.PaymentReference,
                    BuildRefundRequestId(payment.PaymentReference, idempotencyKey),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(
                    (HttpStatusCode)ex.StatusCode,
                    $"PayPal refund for order {order.Id} failed: {ex.Message}",
                    ex.ErrorName);
            }

            var refundStatus = refundResponse.Status ?? "UNKNOWN";
            if (string.Equals(refundStatus, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(refundStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(
                    HttpStatusCode.Conflict,
                    $"PayPal refund for order {order.Id} failed with status {refundStatus}.",
                    "REFUND_FAILED");
            }

            var refundedAmount = PayPalApiClient.ParseMoney(refundResponse.Amount?.Value) ?? refundAmount;
            var refund = new Refund(payment.Id, payment.Currency, refundedAmount, refundStatus, refundResponse.Id!, idempotencyKey);
            _db.Refunds.Add(refund);
            payment.RecordRefund(refund);

            var fullyRefunded = payment.RemainingRefundable() <= 0.0001m;
            order.ApplyRefundStatus(fullyRefunded);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Refunded order {OrderId} amount {Amount} {Currency} with PayPal refund {RefundId}",
                order.Id,
                refund.Amount,
                refund.Currency,
                refund.PayPalRefundId);

            return BuildRefundResponse(order, payment, refund, alreadyProcessed: false, request.CorrelationId());
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken, Guid correlationId)
    {
        var orders = await _db.Orders
            .AsNoTracking()
            .Where(order => order.BuyerId == buyerId)
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Payment)
                .ThenInclude(payment => payment!.Refunds)
            .OrderByDescending(order => order.OrderDate)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var response = new MyOrdersResponse(correlationId);
        foreach (var order in orders)
        {
            response.Orders.Add(new OrderSummaryResponse
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Status = order.Status.ToString(),
                Total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
                Currency = order.Payment?.Currency ?? _payPal.Currency,
                Items = MapOrderItems(order),
                Payment = order.Payment == null ? null : MapPaymentSummary(order.Payment)
            });
        }

        return response;
    }

    public async Task<SavePaymentMethodResponse> SavePaymentMethodAsync(
        string buyerId,
        SavePaymentMethodRequest request,
        CancellationToken cancellationToken)
    {
        var cardDetails = request.Card ?? request;
        var normalized = NormalizeCard(cardDetails);
        var cardRequest = new PayPalCardRequest
        {
            Name = normalized.Name,
            Number = normalized.Number,
            Expiry = normalized.Expiry,
            SecurityCode = normalized.SecurityCode,
            BillingAddress = normalized.BillingAddress
        };

        var merchantCustomerId = BuildMerchantCustomerId(buyerId);
        var tokenResponse = await _payPal.CreatePaymentTokenAsync(
            merchantCustomerId,
            cardRequest,
            $"eshop-vault-{Guid.NewGuid():N}",
            cancellationToken).ConfigureAwait(false);

        var cardResponse = tokenResponse.PaymentSource?.Card;
        var saved = new SavedPaymentMethod(
            buyerId,
            tokenResponse.Id!,
            tokenResponse.Customer?.Id,
            cardResponse?.Brand,
            cardResponse?.LastDigits ?? normalized.Number[^4..],
            cardResponse?.Expiry ?? normalized.Expiry,
            cardResponse?.Name ?? normalized.Name);

        _db.SavedPaymentMethods.Add(saved);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Saved payment method {PaymentMethodId} for buyer {BuyerId} brand {Brand} last4 {Last4}",
            saved.Id,
            buyerId,
            saved.Brand,
            saved.Last4);

        return MapSavedPaymentMethod(saved, request.CorrelationId());
    }

    public async Task<ListPaymentMethodsResponse> ListPaymentMethodsAsync(
        string buyerId,
        CancellationToken cancellationToken,
        Guid correlationId)
    {
        var methods = await _db.SavedPaymentMethods
            .AsNoTracking()
            .Where(method => method.BuyerId == buyerId)
            .OrderByDescending(method => method.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var response = new ListPaymentMethodsResponse(correlationId);
        foreach (var method in methods)
        {
            response.PaymentMethods.Add(MapSavedPaymentMethod(method, Guid.Empty));
        }

        return response;
    }

    public async Task<DeletePaymentMethodResponse> DeletePaymentMethodAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken,
        Guid correlationId)
    {
        var method = await _db.SavedPaymentMethods
            .FirstOrDefaultAsync(saved => saved.Id == paymentMethodId && saved.BuyerId == buyerId, cancellationToken)
            .ConfigureAwait(false);

        if (method == null)
        {
            throw new PaymentOperationException(HttpStatusCode.NotFound, $"Saved payment method {paymentMethodId} was not found.");
        }

        await _payPal.DeletePaymentTokenAsync(method.PayPalPaymentTokenId, cancellationToken).ConfigureAwait(false);
        _db.SavedPaymentMethods.Remove(method);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Deleted payment method {PaymentMethodId} for buyer {BuyerId}", paymentMethodId, buyerId);

        return new DeletePaymentMethodResponse(correlationId)
        {
            PaymentMethodId = paymentMethodId,
            Status = "Deleted"
        };
    }

    public async Task<ReconciliationResponse> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken,
        Guid correlationId)
    {
        if (from >= to)
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "'from' must be earlier than 'to'.");
        }

        var payPalTransactions = await _payPal.SearchTransactionsAsync(from, to, cancellationToken).ConfigureAwait(false);

        var allOrders = await _db.Orders
            .AsNoTracking()
            .Include(order => order.Payment)
                .ThenInclude(payment => payment!.Refunds)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var allOrdersWithPayment = allOrders
            .Where(order => order.Payment != null)
            .ToList();

        var byPayPalOrderId = new Dictionary<string, Order>(StringComparer.Ordinal);
        var byPaymentReference = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        var byAuthorizationId = new Dictionary<string, Order>(StringComparer.Ordinal);
        var byCaptureId = new Dictionary<string, Order>(StringComparer.Ordinal);
        var byRefundId = new Dictionary<string, Order>(StringComparer.Ordinal);

        foreach (var order in allOrdersWithPayment)
        {
            var payment = order.Payment!;
            if (!string.IsNullOrWhiteSpace(payment.PaymentReference))
            {
                byPaymentReference[payment.PaymentReference] = order;
            }

            if (!string.IsNullOrWhiteSpace(payment.PayPalOrderId))
            {
                byPayPalOrderId[payment.PayPalOrderId] = order;
            }

            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                byAuthorizationId[payment.AuthorizationId] = order;
            }

            if (!string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                byCaptureId[payment.CaptureId] = order;
            }

            foreach (var refund in payment.Refunds)
            {
                if (!string.IsNullOrWhiteSpace(refund.PayPalRefundId))
                {
                    byRefundId[refund.PayPalRefundId] = order;
                }
            }
        }

        var ordersInRange = allOrdersWithPayment
            .Where(order => HasPayPalActivity(order.Payment!) && OrderOverlapsRange(order, order.Payment!, from, to))
            .ToDictionary(order => order.Id);

        var matchedOrderIds = new HashSet<int>();
        var transactionResponses = new List<ReconciliationTransactionResponse>();
        var payPalOnly = new List<ReconciliationTransactionResponse>();

        foreach (var info in payPalTransactions)
        {
            var matchedOrder = MatchOrder(info, byPaymentReference, byPayPalOrderId, byAuthorizationId, byCaptureId, byRefundId);
            if (matchedOrder != null)
            {
                matchedOrderIds.Add(matchedOrder.Id);
                ordersInRange[matchedOrder.Id] = matchedOrder;
            }

            var transactionResponse = new ReconciliationTransactionResponse
            {
                TransactionId = info.TransactionId,
                PayPalReferenceId = info.PayPalReferenceId,
                PayPalReferenceIdType = info.PayPalReferenceIdType,
                TransactionEventCode = info.TransactionEventCode,
                TransactionStatus = info.TransactionStatus,
                Amount = PayPalApiClient.ParseMoney(info.TransactionAmount?.Value),
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = PayPalApiClient.ParseMoney(info.FeeAmount?.Value),
                InvoiceId = info.InvoiceId,
                CustomField = info.CustomField,
                TransactionInitiationDate = ParseDateTime(info.TransactionInitiationDate),
                TransactionUpdatedDate = ParseDateTime(info.TransactionUpdatedDate),
                InstrumentType = info.InstrumentType,
                MatchedOrderId = matchedOrder?.Id,
                Matched = matchedOrder != null
            };

            transactionResponses.Add(transactionResponse);
            if (matchedOrder == null)
            {
                payPalOnly.Add(transactionResponse);
            }
        }

        var orderResponses = new List<ReconciliationOrderResponse>();
        var eshopOnly = new List<ReconciliationOrderResponse>();
        foreach (var order in ordersInRange.Values.OrderByDescending(order => order.OrderDate))
        {
            var payment = order.Payment!;
            var matched = matchedOrderIds.Contains(order.Id);
            var orderResponse = new ReconciliationOrderResponse
            {
                OrderId = order.Id,
                OrderStatus = order.Status.ToString(),
                PaymentStatus = payment.Status.ToString(),
                Amount = payment.Amount,
                Currency = payment.Currency,
                PayPalOrderId = payment.PayPalOrderId,
                AuthorizationId = payment.AuthorizationId,
                CaptureId = payment.CaptureId,
                OrderDate = order.OrderDate,
                Matched = matched
            };

            orderResponses.Add(orderResponse);
            if (!matched)
            {
                eshopOnly.Add(orderResponse);
            }
        }

        var response = new ReconciliationResponse(correlationId)
        {
            From = from.ToUniversalTime(),
            To = to.ToUniversalTime(),
            PayPalTransactionCount = transactionResponses.Count,
            EshopOrderCount = orderResponses.Count,
            MatchedCount = transactionResponses.Count(transaction => transaction.Matched),
            PayPalOnlyCount = payPalOnly.Count,
            EshopOnlyCount = eshopOnly.Count,
            Transactions = transactionResponses,
            PayPalOnly = payPalOnly,
            Orders = orderResponses,
            EshopOnly = eshopOnly
        };

        return response;
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Payment)
                .ThenInclude(payment => payment!.Refunds)
            .FirstOrDefaultAsync(order => order.Id == orderId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> EnsureFreshAuthorizationAsync(Order order, Payment payment, CancellationToken cancellationToken)
    {
        var authorizationStatus = payment.AuthorizationStatus ?? string.Empty;
        if (string.Equals(authorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorizationStatus, "CAPTURED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                HttpStatusCode.Conflict,
                $"PayPal authorization {payment.AuthorizationId} for order {order.Id} is {authorizationStatus} and cannot be captured. Cancel the order and ask the shopper to pay again.",
                "AUTHORIZATION_NOT_CAPTURABLE");
        }

        var now = _timeProvider.GetUtcNow();
        if (payment.AuthorizationExpiresAt.HasValue && now >= payment.AuthorizationExpiresAt.Value)
        {
            throw AuthorizationCannotBeRenewedException(order, payment, $"it expired at {payment.AuthorizationExpiresAt.Value:O}");
        }

        var createdAt = payment.AuthorizationCreatedAt ?? now;
        if (now < createdAt.AddDays(3))
        {
            return false;
        }

        return await RenewAuthorizationOrThrowAsync(order, payment, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> RenewAuthorizationOrThrowAsync(Order order, Payment payment, CancellationToken cancellationToken)
    {
        try
        {
            var reauthorization = await _payPal.ReauthorizeAsync(
                payment.AuthorizationId!,
                payment.Amount,
                $"{payment.PaymentReference}-reauthorize-{payment.AuthorizationId}",
                cancellationToken).ConfigureAwait(false);

            var newAuthorizationId = string.IsNullOrWhiteSpace(reauthorization.Id)
                ? payment.AuthorizationId!
                : reauthorization.Id!;
            var newStatus = reauthorization.Status ?? "CREATED";
            var now = _timeProvider.GetUtcNow();
            var newCreatedAt = ParseDateTime(reauthorization.CreateTime) ?? now;
            var newExpiresAt = ParseDateTime(reauthorization.ExpirationTime);

            payment.UpdateAuthorization(newAuthorizationId, newStatus, newCreatedAt, newExpiresAt);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Reauthorized order {OrderId} PayPal authorization {AuthorizationId} status {Status}",
                order.Id,
                payment.AuthorizationId,
                payment.AuthorizationStatus);

            return true;
        }
        catch (PayPalApiException ex)
        {
            throw AuthorizationCannotBeRenewedException(order, payment, ex.Message);
        }
    }

    private PaymentOperationException AuthorizationCannotBeRenewedException(Order order, Payment payment, string detail)
    {
        return new PaymentOperationException(
            HttpStatusCode.Conflict,
            $"The PayPal authorization {payment.AuthorizationId} for order {order.Id} is stale and can no longer be renewed ({detail}). Cancel the order and ask the shopper to pay again with a new order.",
            "AUTHORIZATION_CANNOT_BE_RENEWED");
    }

    private async Task<string?> TryGetAuthorizationStatusAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            var authorization = await _payPal.GetAuthorizationAsync(authorizationId, cancellationToken).ConfigureAwait(false);
            return authorization.Status;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsPayerActionRequired(PayPalAuthorizeOrderResponse response)
    {
        if (string.Equals(response.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return response.Links?.Any(link => string.Equals(link.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool IsPayerActionRequired(PayPalApiException exception)
    {
        if (string.Equals(exception.ErrorName, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return exception.Issues.Any(issue => issue.Contains("PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAuthorizationStaleError(PayPalApiException exception)
    {
        if (exception.Issues.Any(issue => issue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)) ||
            exception.Message.Contains("expired", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return exception.Issues.Any(issue => issue.Contains("AUTHORIZATION", StringComparison.OrdinalIgnoreCase)) &&
               exception.Message.Contains("cannot be captured", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthorizationExpiredError(PayPalApiException exception)
    {
        return exception.Issues.Any(issue => issue.Contains("AUTHORIZATION_EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                                             issue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)) ||
               exception.Message.Contains("expired", StringComparison.OrdinalIgnoreCase);
    }

    private static PaymentOperationException PayerActionRequiredException(int orderId, string? payPalMessage)
    {
        var suffix = string.IsNullOrWhiteSpace(payPalMessage) ? string.Empty : $" PayPal reported: {payPalMessage}";
        return new PaymentOperationException(
            HttpStatusCode.Conflict,
            $"PayPal requires shopper action (browser approval/3-D Secure challenge) to authorize order {orderId}. The card payment cannot be completed without that approval round-trip.{suffix}",
            "PAYER_ACTION_REQUIRED");
    }

    private static Order? MatchOrder(
        PayPalTransactionInfo info,
        Dictionary<string, Order> byPaymentReference,
        Dictionary<string, Order> byPayPalOrderId,
        Dictionary<string, Order> byAuthorizationId,
        Dictionary<string, Order> byCaptureId,
        Dictionary<string, Order> byRefundId)
    {
        if (!string.IsNullOrWhiteSpace(info.TransactionId))
        {
            if (byCaptureId.TryGetValue(info.TransactionId, out var captureOrder)) return captureOrder;
            if (byAuthorizationId.TryGetValue(info.TransactionId, out var authOrder)) return authOrder;
            if (byRefundId.TryGetValue(info.TransactionId, out var refundOrder)) return refundOrder;
        }

        if (!string.IsNullOrWhiteSpace(info.PayPalReferenceId))
        {
            if (byPayPalOrderId.TryGetValue(info.PayPalReferenceId, out var order)) return order;
            if (byCaptureId.TryGetValue(info.PayPalReferenceId, out var captureOrder)) return captureOrder;
            if (byAuthorizationId.TryGetValue(info.PayPalReferenceId, out var authOrder)) return authOrder;
            if (byRefundId.TryGetValue(info.PayPalReferenceId, out var refundOrder)) return refundOrder;
        }

        var markerSource = FirstNonEmpty(info.CustomField, info.InvoiceId);
        if (!string.IsNullOrWhiteSpace(markerSource) &&
            byPaymentReference.TryGetValue(markerSource.Trim(), out var markerOrder))
        {
            return markerOrder;
        }

        return null;
    }

    private static bool HasPayPalActivity(Payment payment)
    {
        return !string.IsNullOrWhiteSpace(payment.PayPalOrderId) ||
               !string.IsNullOrWhiteSpace(payment.AuthorizationId) ||
               !string.IsNullOrWhiteSpace(payment.CaptureId) ||
               payment.Refunds.Count > 0 ||
               payment.Status != PaymentStatus.AwaitingPayment;
    }

    private static bool OrderOverlapsRange(Order order, Payment payment, DateTimeOffset from, DateTimeOffset to)
    {
        if (InRange(order.OrderDate, from, to) ||
            InRange(payment.CreatedAt, from, to) ||
            InRange(payment.UpdatedAt, from, to) ||
            InRange(payment.AuthorizationCreatedAt, from, to) ||
            InRange(payment.CapturedAt, from, to))
        {
            return true;
        }

        return payment.Refunds.Any(refund => InRange(refund.CreatedAt, from, to));
    }

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value >= from && value.Value <= to;
    }

    private static List<OrderItemRequest> ResolveOrderItemRequests(CreateOrderRequest request)
    {
        var items = request.Items ?? request.BasketItems ?? request.OrderItems;
        if (items != null && items.Count > 0)
        {
            return items;
        }

        var catalogItemId = request.CatalogItemId ?? request.ProductId;
        var quantity = request.Quantity ?? request.Units;
        if (catalogItemId.HasValue && quantity.HasValue)
        {
            return new List<OrderItemRequest>
            {
                new() { CatalogItemId = catalogItemId, Quantity = quantity }
            };
        }

        return new List<OrderItemRequest>();
    }

    private static Address BuildShippingAddress(AddressRequest? request)
    {
        if (request == null)
        {
            return new Address("Not provided", "Not provided", "N/A", "US", "00000");
        }

        return new Address(
            FirstNonEmpty(request.Street, request.AddressLine1, request.Line1) ?? "Not provided",
            request.City ?? "Not provided",
            FirstNonEmpty(request.State, request.Region) ?? "N/A",
            FirstNonEmpty(request.Country, request.CountryCode) ?? "US",
            FirstNonEmpty(request.ZipCode, request.PostalCode, request.Zip) ?? "00000");
    }

    private NormalizedCard NormalizeCard(CardDetailsRequest request)
    {
        var number = (FirstNonEmpty(request.Number, request.CardNumber, request.Pan) ?? string.Empty)
            .Replace(" ", string.Empty)
            .Replace("-", string.Empty);

        if (!Regex.IsMatch(number, @"^\d{13,19}$"))
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "A valid card number is required.");
        }

        var rawExpiry = FirstNonEmpty(request.Expiry, request.Expiration, request.ExpiryDate);
        if (string.IsNullOrWhiteSpace(rawExpiry))
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "A card expiry is required in YYYY-MM format.");
        }

        var expiry = NormalizeExpiry(rawExpiry);
        var securityCode = FirstNonEmpty(request.SecurityCode, request.Cvv, request.Cvc) ?? string.Empty;
        if (!Regex.IsMatch(securityCode, @"^\d{3,4}$"))
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "A valid card security code is required.");
        }

        var name = FirstNonEmpty(request.Name, request.CardholderName) ?? "Card Holder";
        var billingAddress = BuildBillingAddress(request);
        return new NormalizedCard(number, expiry, securityCode, name, billingAddress);
    }

    private string NormalizeExpiry(string rawExpiry)
    {
        var value = rawExpiry.Trim();
        int year;
        int month;

        var yearFirst = Regex.Match(value, @"^(\d{4})[-/](\d{1,2})$");
        var monthFirst = Regex.Match(value, @"^(\d{1,2})[-/](\d{2,4})$");
        var compact = Regex.Match(value, @"^(\d{4})(\d{2})$");

        if (yearFirst.Success)
        {
            year = int.Parse(yearFirst.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(yearFirst.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else if (monthFirst.Success)
        {
            month = int.Parse(monthFirst.Groups[1].Value, CultureInfo.InvariantCulture);
            year = int.Parse(monthFirst.Groups[2].Value, CultureInfo.InvariantCulture);
            if (year < 100)
            {
                year += 2000;
            }
        }
        else if (compact.Success)
        {
            year = int.Parse(compact.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(compact.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "Card expiry must be in YYYY-MM format.");
        }

        if (month < 1 || month > 12)
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "Card expiry month is invalid.");
        }

        var now = _timeProvider.GetUtcNow();
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "Card expiry must be in the future.");
        }

        return $"{year:D4}-{month:D2}";
    }

    private static PayPalAddress? BuildBillingAddress(CardDetailsRequest request)
    {
        var address = request.BillingAddress;
        if (address == null &&
            (request.AddressLine1 != null || request.AddressLine2 != null || request.City != null ||
             request.State != null || request.PostalCode != null || request.ZipCode != null || request.CountryCode != null))
        {
            address = new AddressRequest
            {
                AddressLine1 = request.AddressLine1,
                AddressLine2 = request.AddressLine2,
                City = request.City,
                State = request.State,
                PostalCode = request.PostalCode,
                ZipCode = request.ZipCode,
                CountryCode = request.CountryCode
            };
        }

        if (address == null)
        {
            return null;
        }

        return new PayPalAddress
        {
            AddressLine1 = FirstNonEmpty(address.AddressLine1, address.Line1, address.Street),
            AddressLine2 = FirstNonEmpty(address.AddressLine2, address.Line2),
            AdminArea2 = address.City,
            AdminArea1 = FirstNonEmpty(address.State, address.Region),
            PostalCode = FirstNonEmpty(address.PostalCode, address.ZipCode, address.Zip),
            CountryCode = (FirstNonEmpty(address.CountryCode, address.Country) ?? "US").ToUpperInvariant()
        };
    }

    private static string BuildMerchantCustomerId(string buyerId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(buyerId));
        return "eshop-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static string BuildRefundRequestId(string paymentReference, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{paymentReference}:{idempotencyKey}"));
        return "eshop-refund-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static DateTimeOffset? ParseDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static SemaphoreSlim GetOrderLock(int orderId)
    {
        return OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
    }

    private static List<OrderItemResponse> MapOrderItems(Order order)
    {
        return order.OrderItems.Select(item => new OrderItemResponse
        {
            CatalogItemId = item.ItemOrdered.CatalogItemId,
            ProductName = item.ItemOrdered.ProductName,
            UnitPrice = item.UnitPrice,
            Units = item.Units,
            LineTotal = item.UnitPrice * item.Units
        }).ToList();
    }

    private static PaymentSummaryResponse MapPaymentSummary(Payment payment)
    {
        return new PaymentSummaryResponse
        {
            Status = payment.Status.ToString(),
            Amount = payment.Amount,
            Currency = payment.Currency,
            PaymentReference = payment.PaymentReference,
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationCreatedAt = payment.AuthorizationCreatedAt,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            CapturedAt = payment.CapturedAt,
            CardBrand = payment.CardBrand,
            CardLast4 = payment.CardLast4,
            SavedPaymentMethodId = payment.SavedPaymentMethodId,
            TotalRefunded = payment.TotalRefunded(),
            RemainingRefundable = payment.RemainingRefundable(),
            Refunds = payment.Refunds.Select(refund => new RefundSummaryResponse
            {
                RefundId = refund.PayPalRefundId,
                Amount = refund.Amount,
                Currency = refund.Currency,
                Status = refund.Status,
                IdempotencyKey = refund.IdempotencyKey,
                CreatedAt = refund.CreatedAt
            }).ToList()
        };
    }

    private static SavePaymentMethodResponse MapSavedPaymentMethod(SavedPaymentMethod method, Guid correlationId)
    {
        return new SavePaymentMethodResponse(correlationId)
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    private static PayOrderResponse BuildPayResponse(Order order, Payment payment, bool alreadyAuthorized, Guid correlationId)
    {
        return new PayOrderResponse(correlationId)
        {
            OrderId = order.Id,
            OrderStatus = order.Status.ToString(),
            PaymentStatus = payment.Status.ToString(),
            Amount = payment.Amount,
            Currency = payment.Currency,
            PaymentReference = payment.PaymentReference,
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            CardBrand = payment.CardBrand,
            CardLast4 = payment.CardLast4,
            SavedPaymentMethodId = payment.SavedPaymentMethodId,
            AlreadyAuthorized = alreadyAuthorized
        };
    }

    private static FulfilOrderResponse BuildFulfilResponse(Order order, Payment payment, bool reauthorized, Guid correlationId)
    {
        return new FulfilOrderResponse(correlationId)
        {
            OrderId = order.Id,
            OrderStatus = order.Status.ToString(),
            PaymentStatus = payment.Status.ToString(),
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            Reauthorized = reauthorized,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount ?? 0m,
            PayPalFee = payment.PayPalFee ?? 0m,
            NetAmount = payment.NetAmount ?? 0m,
            Currency = payment.Currency,
            CapturedAt = payment.CapturedAt
        };
    }

    private static CancelOrderResponse BuildCancelResponse(Order order, Payment? payment, bool voided, Guid correlationId)
    {
        return new CancelOrderResponse(correlationId)
        {
            OrderId = order.Id,
            OrderStatus = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString() ?? string.Empty,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            Voided = voided
        };
    }

    private static RefundOrderResponse BuildRefundResponse(
        Order order,
        Payment payment,
        Refund refund,
        bool alreadyProcessed,
        Guid correlationId)
    {
        return new RefundOrderResponse(correlationId)
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            LocalRefundId = refund.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            TotalRefunded = payment.TotalRefunded(),
            RemainingRefundable = payment.RemainingRefundable(),
            PaymentStatus = payment.Status.ToString(),
            OrderStatus = order.Status.ToString(),
            AlreadyProcessed = alreadyProcessed
        };
    }

    private sealed record NormalizedCard(
        string Number,
        string Expiry,
        string SecurityCode,
        string Name,
        PayPalAddress? BillingAddress);
}

