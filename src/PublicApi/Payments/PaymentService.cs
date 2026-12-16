using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using SdkAddress = PayPalServerSdk.Models.Address;
using SdkOrder = PayPalServerSdk.Models.Order;
using DomainOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService : IPaymentService
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private static readonly RequestOptions ReadOptions = new() { MaxRetries = 2 };

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly IOptions<PayPalOptions> _options;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PaymentService> _logger;
    private readonly OrderLockProvider _locks;

    public PaymentService(
        CatalogContext db,
        PayPalServerSdkClient paypal,
        IOptions<PayPalOptions> options,
        IConfiguration configuration,
        ILogger<PaymentService> logger,
        OrderLockProvider locks)
    {
        _db = db;
        _paypal = paypal;
        _options = options;
        _configuration = configuration;
        _logger = logger;
        _locks = locks;
    }

    private string Currency => _options.Value.Currency.Trim();

    public async Task<PlaceOrderResponse> PlaceOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken cancellationToken)
    {
        var requestedItems = request.Items ?? request.OrderItems;
        if (requestedItems == null || requestedItems.Count == 0)
        {
            throw new PaymentException(400, "At least one order item is required.");
        }

        var normalizedItems = new List<(int CatalogItemId, int Quantity)>();
        foreach (var item in requestedItems)
        {
            var catalogItemId = item.CatalogItemId > 0 ? item.CatalogItemId : item.ProductId ?? item.ItemId ?? 0;
            var quantity = item.Quantity > 0 ? item.Quantity : item.Units ?? item.Qty ?? 0;
            if (catalogItemId <= 0 || quantity <= 0)
            {
                throw new PaymentException(400, "Each order item requires a positive catalogItemId and quantity.");
            }
            normalizedItems.Add((catalogItemId, quantity));
        }

        var itemIds = normalizedItems.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _db.CatalogItems.Where(c => itemIds.Contains(c.Id)).ToListAsync(cancellationToken);
        var missing = itemIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentException(404, $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var (catalogItemId, quantity) in normalizedItems)
        {
            var catalogItem = catalogItems.First(c => c.Id == catalogItemId);
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, catalogItem.PictureUri ?? string.Empty);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, quantity));
        }

        var shipping = BuildDomainAddress(request.ShippingAddress);
        var order = new DomainOrder(buyerId, shipping, orderItems);
        order.SetCurrency(Currency);

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        return new PlaceOrderResponse
        {
            OrderId = order.Id,
            Total = order.Total(),
            Currency = Currency,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfillmentStatus = order.FulfillmentStatus.ToString()
        };
    }

    public async Task<OrderPaymentResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        using var orderLock = await _locks.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentException(404, "Order not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Captured
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            return await MapOrderAsync(order, cancellationToken);
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentException(409, "Order has been cancelled.");
        }

        SavedPaymentMethod? savedMethod = null;
        var hasCardInput = HasCardInput(request);
        var requestedPaymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId;
        if (requestedPaymentMethodId.HasValue)
        {
            if (hasCardInput)
            {
                throw new PaymentException(400, "Provide either card details or paymentMethodId, not both.");
            }

            savedMethod = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                m => m.Id == requestedPaymentMethodId.Value && m.BuyerId == buyerId && m.IsActive,
                cancellationToken);
            if (savedMethod == null)
            {
                throw new PaymentException(404, "Saved payment method not found.");
            }
        }
        else if (!hasCardInput)
        {
            throw new PaymentException(400, "Card details or paymentMethodId is required.");
        }

        var cardInput = savedMethod == null ? BuildCardInput(request) : null;
        var total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0)
        {
            throw new PaymentException(400, "Order total must be greater than zero.");
        }

        var resuming = order.PaymentStatus == OrderPaymentStatus.Authorizing
            && !string.IsNullOrWhiteSpace(order.PayPalOrderId);
        var attempt = resuming ? order.PaymentAttempt : order.PaymentAttempt + 1;
        var claimKey = $"order:{orderId}:pay";
        var paypalRequestId = $"eshop-{orderId}-pay-{attempt}-{ShortHash(Guid.NewGuid().ToString("N"))}";
        var claim = await AcquireClaimAsync(claimKey, "pay", orderId, paypalRequestId, cancellationToken);
        if (claim == null)
        {
            var current = await LoadOrderAsync(orderId, cancellationToken);
            return await MapOrderAsync(current!, cancellationToken);
        }

        try
        {
            if (!resuming)
            {
                order.BeginPaymentAttempt(Currency);
                await _db.SaveChangesAsync(cancellationToken);
            }

            SdkOrder createdOrder;
            if (resuming)
            {
                createdOrder = new SdkOrder { Id = order.PayPalOrderId };
            }
            else
            {
                var createRequest = new CreateOrderRequest
                {
                    PayPalRequestId = claim.PayPalRequestId + "-c",
                    Prefer = "return=representation",
                    Body = new OrderRequest
                    {
                        Intent = CheckoutPaymentIntent.Authorize,
                        PurchaseUnits = new List<PurchaseUnitRequest>
                        {
                            new()
                            {
                                Amount = new AmountWithBreakdown
                                {
                                    CurrencyCode = Currency,
                                    Value = FormatAmount(total)
                                },
                                CustomId = BuildCustomId(orderId),
                                InvoiceId = BuildUniqueInvoiceId(orderId, attempt),
                                Description = $"eShop order {orderId}"
                            }
                        }
                    }
                };

                createdOrder = await CreateOrderWithSettlementAsync(createRequest, cancellationToken);
                if (string.IsNullOrWhiteSpace(createdOrder.Id))
                {
                    throw new PaymentException(502, "PayPal did not return an order id.");
                }

                order.SetPayPalOrderId(createdOrder.Id);
                await _db.SaveChangesAsync(cancellationToken);
            }

            var paymentSource = savedMethod != null
                ? new OrderAuthorizeRequestPaymentSource
                {
                    Card = new CardRequest
                    {
                        VaultId = savedMethod.PayPalTokenId,
                        StoredCredential = new CardStoredCredential
                        {
                            PaymentInitiator = PaymentInitiator.Customer,
                            PaymentType = StoredPaymentSourcePaymentType.OneTime,
                            Usage = StoredPaymentSourceUsageType.Subsequent
                        }
                    }
                }
                : new OrderAuthorizeRequestPaymentSource
                {
                    Card = ToSdkCardRequest(cardInput!)
                };

            var authorizeRequest = new AuthorizeOrderRequest
            {
                Id = createdOrder.Id!,
                PayPalRequestId = claim.PayPalRequestId + "-a",
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest { PaymentSource = paymentSource }
            };

            var authorizeResponse = await AuthorizeWithSettlementAsync(authorizeRequest, createdOrder.Id!, cancellationToken);

            if (authorizeResponse.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
            {
                throw new PaymentException(409,
                    "PayPal requires shopper approval in a browser (PAYER_ACTION_REQUIRED). This integration does not support a browser approval round-trip.");
            }

            var authorization = authorizeResponse.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
                .FirstOrDefault();

            if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                throw new PaymentException(502, "PayPal did not return an authorization for the order.");
            }

            order.MarkAuthorized(
                createdOrder.Id!,
                authorization.Id!,
                authorization.Status?.ToString() ?? authorizeResponse.Status?.ToString(),
                ParseDate(authorization.ExpirationTime),
                total,
                savedMethod?.Id);
            claim.Complete(authorization.Id);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Order {OrderId} authorized in PayPal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount} {Currency}",
                orderId, createdOrder.Id, authorization.Id, total, Currency);

            return await MapOrderAsync(order, cancellationToken);
        }
        catch (PaymentException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            if (order.PaymentStatus == OrderPaymentStatus.Authorizing)
            {
                order.ResetFailedPaymentAttempt();
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            _logger.LogWarning(ex, "Payment failed for order {OrderId}. PayPal debug id: {DebugId}", orderId, ex.PayPalDebugId);
            throw;
        }
        catch (OperationCanceledException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            if (order.PaymentStatus == OrderPaymentStatus.Authorizing)
            {
                order.ResetFailedPaymentAttempt();
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            _logger.LogError(ex, "Unexpected error paying order {OrderId}", orderId);
            throw new PaymentException(502, "Payment could not be completed.", null, ex);
        }
    }

    public async Task<OrderPaymentResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await _locks.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentException(404, "Order not found.");
        }

        if (order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled
            || order.PaymentStatus is OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
        {
            return await MapOrderAsync(order, cancellationToken);
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentException(409, "Order has been cancelled and cannot be fulfilled.");
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(409, "Order must be authorized before it can be fulfilled.");
        }

        var claim = await AcquireClaimAsync(
            $"order:{orderId}:fulfil",
            "fulfil",
            orderId,
            $"eshop-{orderId}-fulfil-{ShortHash(Guid.NewGuid().ToString("N"))}",
            cancellationToken);
        if (claim == null)
        {
            var current = await LoadOrderAsync(orderId, cancellationToken);
            return await MapOrderAsync(current!, cancellationToken);
        }

        try
        {
            var authorizationId = order.PayPalAuthorizationId!;
            var stale = order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow;
            if (stale)
            {
                authorizationId = await RenewAuthorizationAsync(order, authorizationId, claim.PayPalRequestId, cancellationToken);
            }

            CapturedPayment captured;
            try
            {
                captured = await CaptureWithSettlementAsync(order, authorizationId, claim.PayPalRequestId, cancellationToken);
            }
            catch (PaymentException ex) when (!stale && (ex.StatusCode == 422 || ex.StatusCode == 400))
            {
                _logger.LogInformation(ex, "Capture for order {OrderId} failed; attempting authorization renewal", orderId);
                authorizationId = await RenewAuthorizationAsync(order, authorizationId, claim.PayPalRequestId, cancellationToken);
                captured = await CaptureWithSettlementAsync(order, authorizationId, claim.PayPalRequestId, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(captured.Id))
            {
                throw new PaymentException(502, "PayPal did not return a capture id.");
            }

            if (captured.SellerReceivableBreakdown?.PaypalFee == null || captured.SellerReceivableBreakdown?.NetAmount == null)
            {
                try
                {
                    var detailed = await _paypal.Payments.GetCapturedPayment(
                        new GetCapturedPaymentRequest { CaptureId = captured.Id! },
                        ReadOptions,
                        cancellationToken);
                    if (detailed.SellerReceivableBreakdown != null)
                    {
                        captured = captured with
                        {
                            Amount = detailed.Amount ?? captured.Amount,
                            SellerReceivableBreakdown = detailed.SellerReceivableBreakdown
                        };
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not fetch detailed capture {CaptureId} for order {OrderId}", captured.Id, orderId);
                }
            }

            var capturedAmount = ParseMoney(captured.Amount?.Value)
                ?? ParseMoney(captured.SellerReceivableBreakdown?.GrossAmount?.Value)
                ?? Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
            var fee = ParseMoney(captured.SellerReceivableBreakdown?.PaypalFee?.Value);
            var net = ParseMoney(captured.SellerReceivableBreakdown?.NetAmount?.Value);
            var currency = captured.Amount?.CurrencyCode
                ?? captured.SellerReceivableBreakdown?.GrossAmount?.CurrencyCode
                ?? order.Currency
                ?? Currency;

            order.MarkCaptured(
                captured.Id!,
                captured.Status?.ToString(),
                capturedAmount,
                fee,
                net,
                currency);
            claim.Complete(captured.Id);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Order {OrderId} captured in PayPal capture {CaptureId}, gross {Gross}, fee {Fee}, net {Net} {Currency}",
                orderId, captured.Id, capturedAmount, fee, net, currency);

            return await MapOrderAsync(order, cancellationToken);
        }
        catch (PaymentException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogWarning(ex, "Fulfilment failed for order {OrderId}. PayPal debug id: {DebugId}", orderId, ex.PayPalDebugId);
            throw;
        }
        catch (OperationCanceledException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error fulfilling order {OrderId}", orderId);
            throw new PaymentException(502, "Order fulfilment could not be completed.", null, ex);
        }
    }

    public async Task<OrderPaymentResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await _locks.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentException(404, "Order not found.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            return await MapOrderAsync(order, cancellationToken);
        }

        if (order.PaymentStatus is OrderPaymentStatus.Captured
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded
            || order.FulfillmentStatus == OrderFulfillmentStatus.Fulfilled)
        {
            throw new PaymentException(409, "A fulfilled or captured order cannot be cancelled; use a refund instead.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment)
        {
            order.MarkCancelled();
            await _db.SaveChangesAsync(cancellationToken);
            return await MapOrderAsync(order, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(409, "Order has no PayPal authorization to release.");
        }

        var claim = await AcquireClaimAsync(
            $"order:{orderId}:cancel",
            "cancel",
            orderId,
            $"eshop-{orderId}-cancel-{ShortHash(Guid.NewGuid().ToString("N"))}",
            cancellationToken);
        if (claim == null)
        {
            var current = await LoadOrderAsync(orderId, cancellationToken);
            return await MapOrderAsync(current!, cancellationToken);
        }

        try
        {
            var authorizationId = order.PayPalAuthorizationId!;
            var request = new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = claim.PayPalRequestId + "-void",
                Prefer = "return=representation"
            };

            PaymentAuthorization response;
            try
            {
                response = await _paypal.Payments.VoidPayment(request, WriteOptions, cancellationToken);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var existing = await TryGetAuthorizationAsync(authorizationId, cancellationToken);
                    if (existing?.Status == AuthorizationStatus.Voided)
                    {
                        response = existing;
                    }
                    else
                    {
                        throw FromVoidError(ex);
                    }
                }
                else
                {
                    throw FromVoidError(ex);
                }
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "VoidPayment connection failure for order {OrderId}; settling via GetAuthorizedPayment", orderId);
                PaymentAuthorization? existing = null;
                try
                {
                    existing = await TryGetAuthorizationAsync(authorizationId, cancellationToken);
                }
                catch (Exception settleEx)
                {
                    _logger.LogWarning(settleEx, "Could not settle void for order {OrderId}", orderId);
                }

                if (existing?.Status == AuthorizationStatus.Voided)
                {
                    response = existing;
                }
                else
                {
                    try
                    {
                        response = await _paypal.Payments.VoidPayment(request, WriteOptions, cancellationToken);
                    }
                    catch (ApiException<VoidPaymentError> ex2)
                    {
                        throw FromVoidError(ex2);
                    }
                    catch (SdkConnectionException ex2)
                    {
                        throw new PaymentException(502, "PayPal void outcome is unknown; retry cancellation or reconcile.", null, ex2);
                    }
                }
            }
            catch (ResponseDeserializationException ex)
            {
                throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
            }

            order.MarkAuthorizationRenewed(response.Id ?? authorizationId, response.Status?.ToString() ?? "VOIDED", null);
            order.MarkCancelled();
            claim.Complete(response.Id ?? authorizationId);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} voided", orderId, authorizationId);
            return await MapOrderAsync(order, cancellationToken);
        }
        catch (PaymentException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogWarning(ex, "Cancellation failed for order {OrderId}. PayPal debug id: {DebugId}", orderId, ex.PayPalDebugId);
            throw;
        }
        catch (OperationCanceledException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error cancelling order {OrderId}", orderId);
            throw new PaymentException(502, "Order cancellation could not be completed.", null, ex);
        }
    }

    public async Task<RefundOrderResponse> RefundOrderAsync(
        string buyerId,
        int orderId,
        RefundOrderRequest request,
        string? headerIdempotencyKey,
        CancellationToken cancellationToken)
    {
        using var orderLock = await _locks.AcquireAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentException(404, "Order not found.");
        }

        var idempotencyKey = request.IdempotencyKey ?? request.IdempotencyKeySnake ?? headerIdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentException(400, "An idempotency key is required for refunds.");
        }
        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 256)
        {
            throw new PaymentException(400, "Idempotency key must be 256 characters or fewer.");
        }

        var existingRefund = await _db.PaymentRefunds.AsNoTracking()
            .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existingRefund != null)
        {
            return MapRefundResponse(order, existingRefund);
        }

        if (order.PaymentStatus is not (OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
            || string.IsNullOrWhiteSpace(order.PayPalCaptureId))
        {
            throw new PaymentException(409, "Only a captured (fulfilled) order can be refunded.");
        }

        var capturedAmount = order.CapturedAmount ?? Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var remaining = Math.Round(capturedAmount - order.RefundedAmount, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0)
        {
            throw new PaymentException(409, "Order has already been fully refunded.");
        }

        var requestedAmount = request.Amount.HasValue
            ? Math.Round(request.Amount.Value, 2, MidpointRounding.AwayFromZero)
            : remaining;
        if (requestedAmount <= 0)
        {
            throw new PaymentException(400, "Refund amount must be greater than zero.");
        }
        if (requestedAmount > remaining)
        {
            throw new PaymentException(400,
                $"Refund amount {requestedAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount of {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.");
        }

        var shortKey = ShortHash(idempotencyKey);
        var claimKey = $"order:{orderId}:refund:{shortKey}";
        var paypalRequestId = $"eshop-{orderId}-refund-{ShortHash(Guid.NewGuid().ToString("N"))}";
        var customId = $"ES-RF-{shortKey}";
        var claim = await AcquireClaimAsync(claimKey, "refund", orderId, paypalRequestId, cancellationToken);
        if (claim == null)
        {
            existingRefund = await _db.PaymentRefunds.AsNoTracking()
                .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
            if (existingRefund != null)
            {
                return MapRefundResponse(order, existingRefund);
            }
            throw new PaymentException(409, "A refund with this idempotency key is already in progress.");
        }

        try
        {
            var refundRequest = new RefundCapturedPaymentRequest
            {
                CaptureId = order.PayPalCaptureId!,
                PayPalRequestId = claim.PayPalRequestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = new Money
                    {
                        CurrencyCode = order.Currency ?? Currency,
                        Value = FormatAmount(requestedAmount)
                    },
                    CustomId = customId,
                    NoteToPayer = request.Reason ?? request.NoteToPayer
                }
            };

            Refund refund;
            try
            {
                refund = await _paypal.Payments.RefundCapturedPayment(refundRequest, WriteOptions, cancellationToken);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                throw FromRefundError(ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Refund connection failure for order {OrderId}; settling via GetOrder", orderId);
                Refund? settled = null;
                try
                {
                    settled = await FindRefundOnOrderAsync(order.PayPalOrderId, customId, cancellationToken);
                }
                catch (Exception settleEx)
                {
                    _logger.LogWarning(settleEx, "Could not settle refund for order {OrderId}", orderId);
                }

                if (settled != null)
                {
                    refund = settled;
                }
                else
                {
                    try
                    {
                        refund = await _paypal.Payments.RefundCapturedPayment(refundRequest, WriteOptions, cancellationToken);
                    }
                    catch (ApiException<RefundCapturedPaymentError> ex2)
                    {
                        throw FromRefundError(ex2);
                    }
                    catch (SdkConnectionException ex2)
                    {
                        claim.MarkUnknown();
                        await _db.SaveChangesAsync(CancellationToken.None);
                        throw new PaymentException(502,
                            "PayPal refund outcome is unknown; retry the same idempotency key or reconcile before issuing another refund.",
                            null, ex2);
                    }
                }
            }

            var refundId = refund.Id ?? $"local-{shortKey}";
            var status = refund.Status?.ToString() ?? "COMPLETED";
            var currency = refund.Amount?.CurrencyCode ?? order.Currency ?? Currency;
            var refundEntity = new PaymentRefund(orderId, refundId, idempotencyKey, requestedAmount, currency, status);
            _db.PaymentRefunds.Add(refundEntity);
            order.MarkRefunded(requestedAmount, refund.Status?.ToString());
            claim.Complete(refundId);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Order {OrderId} refunded {Amount} {Currency} via PayPal refund {RefundId}, status {Status}",
                orderId, requestedAmount, currency, refundId, status);

            return MapRefundResponse(order, refundEntity);
        }
        catch (PaymentException ex)
        {
            var existingClaim = await _db.PaymentOperations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimKey, cancellationToken);
            if (existingClaim?.Status != "Unknown")
            {
                await ReleaseClaimAsync(claim, cancellationToken);
            }
            _logger.LogWarning(ex, "Refund failed for order {OrderId}. PayPal debug id: {DebugId}", orderId, ex.PayPalDebugId);
            throw;
        }
        catch (OperationCanceledException)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogError(ex, "Unexpected error refunding order {OrderId}", orderId);
            throw new PaymentException(502, "Refund could not be completed.", null, ex);
        }
    }

    public async Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = await _db.PaymentRefunds
            .Where(r => orderIds.Contains(r.OrderId))
            .ToListAsync(cancellationToken);

        var response = new MyOrdersResponse();
        foreach (var order in orders)
        {
            response.Orders.Add(await MapOrderAsync(order, cancellationToken, refunds.Where(r => r.OrderId == order.Id).ToList()));
        }
        return response;
    }

    public async Task<ReconciliationResponse> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw new PaymentException(400, "'to' must be greater than or equal to 'from'.");
        }

        var response = new ReconciliationResponse
        {
            From = from,
            To = to
        };

        var seenTransactionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawTransactions = new List<TransactionDetails>();

        var windowStart = from;
        while (windowStart <= to)
        {
            var windowEnd = windowStart.AddDays(30) < to ? windowStart.AddDays(30) : to;
            var page = 1;
            const int pageSize = 500;
            const int maxPagesPerWindow = 1000;

            while (true)
            {
                var request = new SearchTransactionsRequest
                {
                    StartDate = FormatPayPalDate(windowStart),
                    EndDate = FormatPayPalDate(windowEnd),
                    Page = page,
                    PageSize = pageSize,
                    Fields = "transaction_info",
                    BalanceAffectingRecordsOnly = "N"
                };

                SearchResponse pageResponse;
                try
                {
                    pageResponse = await _paypal.TransactionSearch.SearchTransactions(request, ReadOptions, cancellationToken);
                }
                catch (ApiException<RawError> ex)
                {
                    response.Complete = false;
                    var message = $"PayPal transaction search failed with HTTP {(int)ex.StatusCode}: {Truncate(ex.Error.ReadAsString(), 300)}";
                    response.Errors.Add(message);
                    _logger.LogWarning(ex, "Reconciliation transaction search failed for {Start} - {End} page {Page}", windowStart, windowEnd, page);
                    break;
                }
                catch (ResponseDeserializationException ex)
                {
                    response.Complete = false;
                    response.Errors.Add("PayPal returned a transaction search response that could not be processed.");
                    _logger.LogWarning(ex, "Reconciliation transaction search deserialization failed");
                    break;
                }
                catch (SdkConnectionException ex)
                {
                    response.Complete = false;
                    response.Errors.Add($"PayPal transaction search connection failure: {ex.Message}");
                    _logger.LogWarning(ex, "Reconciliation transaction search connection failure");
                    break;
                }

                response.PagesFetched++;
                var details = pageResponse.TransactionDetails ?? Array.Empty<TransactionDetails>();
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    var key = $"{info?.TransactionId}|{info?.TransactionEventCode}|{info?.TransactionInitiationDate}|{info?.PaypalReferenceId}";
                    if (seenTransactionKeys.Add(key))
                    {
                        rawTransactions.Add(detail);
                    }
                }

                var totalPages = pageResponse.TotalPages ?? 0;
                if (details.Count == 0)
                {
                    break;
                }
                if (totalPages > 0 && page >= totalPages)
                {
                    break;
                }
                if (totalPages == 0 && details.Count < pageSize)
                {
                    break;
                }
                if (page >= maxPagesPerWindow)
                {
                    response.Complete = false;
                    response.Errors.Add($"Transaction search page cap ({maxPagesPerWindow}) reached for {windowStart:O} - {windowEnd:O}.");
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

        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .ToListAsync(cancellationToken);
        var refunds = await _db.PaymentRefunds.ToListAsync(cancellationToken);

        var ordersByCustomId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ordersByInvoiceId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ordersByPayPalReference = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var order in orders)
        {
            ordersByCustomId[BuildCustomId(order.Id)] = order.Id;
            AddPayPalReference(ordersByPayPalReference, order.PayPalOrderId, order.Id);
            AddPayPalReference(ordersByPayPalReference, order.PayPalAuthorizationId, order.Id);
            AddPayPalReference(ordersByPayPalReference, order.PayPalCaptureId, order.Id);
        }
        foreach (var refund in refunds)
        {
            AddPayPalReference(ordersByPayPalReference, refund.PayPalRefundId, refund.OrderId);
        }

        var matchedOrderIds = new HashSet<int>();

        foreach (var detail in rawTransactions)
        {
            var info = detail.TransactionInfo;
            if (info == null)
            {
                continue;
            }

            int? matchedOrderId = null;
            string? matchMethod = null;

            if (!string.IsNullOrWhiteSpace(info.CustomField) && ordersByCustomId.TryGetValue(info.CustomField!, out var byCustom))
            {
                matchedOrderId = byCustom;
                matchMethod = "custom_id";
            }
            else if (!string.IsNullOrWhiteSpace(info.InvoiceId) && ordersByInvoiceId.TryGetValue(info.InvoiceId!, out var byInvoice))
            {
                matchedOrderId = byInvoice;
                matchMethod = "invoice_id";
            }
            else if (!string.IsNullOrWhiteSpace(info.TransactionId) && ordersByPayPalReference.TryGetValue(info.TransactionId!, out var byTx))
            {
                matchedOrderId = byTx;
                matchMethod = "paypal_transaction_id";
            }
            else if (!string.IsNullOrWhiteSpace(info.PaypalReferenceId) && ordersByPayPalReference.TryGetValue(info.PaypalReferenceId!, out var byRef))
            {
                matchedOrderId = byRef;
                matchMethod = "paypal_reference_id";
            }

            if (matchedOrderId.HasValue)
            {
                matchedOrderIds.Add(matchedOrderId.Value);
            }

            var dto = new ReconciliationTransactionDto
            {
                TransactionId = info.TransactionId,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                Amount = ParseMoney(info.TransactionAmount?.Value),
                Currency = info.TransactionAmount?.CurrencyCode,
                Fee = ParseMoney(info.FeeAmount?.Value),
                InitiationDate = info.TransactionInitiationDate,
                CustomId = info.CustomField,
                InvoiceId = info.InvoiceId,
                PayPalReferenceId = info.PaypalReferenceId,
                MatchedOrderId = matchedOrderId,
                MatchMethod = matchMethod
            };

            response.PayPalTransactions.Add(dto);
            if (matchedOrderId.HasValue)
            {
                response.MatchedCount++;
            }
            else
            {
                response.UnmatchedPayPalTransactions.Add(dto);
            }
        }

        foreach (var order in orders)
        {
            if (order.PaymentStatus is not (OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded))
            {
                continue;
            }

            var effectiveDate = order.AuthorizedAt ?? order.OrderDate;
            if (effectiveDate < from || effectiveDate > to)
            {
                continue;
            }

            if (matchedOrderIds.Contains(order.Id))
            {
                continue;
            }

            response.UnmatchedOrders.Add(new ReconciliationOrderDto
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfillmentStatus = order.FulfillmentStatus.ToString(),
                Total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
                Currency = order.Currency ?? Currency,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.PayPalAuthorizationId,
                CaptureId = order.PayPalCaptureId,
                OrderDate = order.OrderDate,
                AuthorizedAt = order.AuthorizedAt
            });
        }

        return response;
    }

    public async Task<SavePaymentMethodResponse> SavePaymentMethodAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken)
    {
        if (!HasCardInput(request))
        {
            throw new PaymentException(400, "Card details are required.");
        }

        var cardInput = BuildCardInput(request);
        var customerId = StableCustomerId(buyerId);

        var setupRequest = new CreateSetupTokenRequest
        {
            PayPalRequestId = $"eshop-vault-setup-{ShortHash(customerId + ":" + Guid.NewGuid().ToString("N"))}",
            Body = new SetupTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = customerId },
                PaymentSource = new SetupTokenRequestPaymentSource
                {
                    Card = new SetupTokenRequestCard
                    {
                        Name = cardInput.Name,
                        Number = cardInput.Number,
                        Expiry = cardInput.Expiry,
                        SecurityCode = cardInput.SecurityCode,
                        BillingAddress = cardInput.BillingAddress,
                        VerificationMethod = VaultCardVerificationMethod.ScaWhenRequired,
                        ExperienceContext = new VaultCardExperienceContext
                        {
                            ReturnUrl = BuildWebUrl("payment/return"),
                            CancelUrl = BuildWebUrl("payment/cancel"),
                            VaultInstruction = VaultInstructionAction.OnCreatePaymentTokens
                        }
                    }
                }
            }
        };

        SetupTokenResponse setupResponse;
        try
        {
            setupResponse = await _paypal.Vault.CreateSetupToken(setupRequest, WriteOptions, cancellationToken);
        }
        catch (ApiException<CreateSetupTokenError> ex)
        {
            throw FromVaultError("create setup token", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            try
            {
                setupResponse = await _paypal.Vault.CreateSetupToken(setupRequest, WriteOptions, cancellationToken);
            }
            catch (ApiException<CreateSetupTokenError> ex2)
            {
                throw FromVaultError("create setup token", ex2);
            }
            catch (SdkConnectionException ex2)
            {
                throw new PaymentException(502, "PayPal vaulting outcome is unknown; retry saving the card.", null, ex2);
            }
        }

        if (setupResponse.Status == PaymentTokenStatus.PayerActionRequired)
        {
            throw new PaymentException(409,
                "PayPal requires shopper approval in a browser (PAYER_ACTION_REQUIRED) to save this card. This integration does not support a browser approval round-trip.");
        }
        if (string.IsNullOrWhiteSpace(setupResponse.Id))
        {
            throw new PaymentException(502, "PayPal did not return a setup token id.");
        }

        var paymentTokenRequest = new CreatePaymentTokenRequest
        {
            PayPalRequestId = $"eshop-vault-token-{ShortHash(setupResponse.Id!)}",
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = customerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Token = new VaultTokenRequest
                    {
                        Id = setupResponse.Id!,
                        Type = VaultTokenRequestType.SetupToken
                    }
                }
            }
        };

        PaymentTokenResponse tokenResponse;
        try
        {
            tokenResponse = await _paypal.Vault.CreatePaymentToken(paymentTokenRequest, WriteOptions, cancellationToken);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            throw FromVaultError("create payment token", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "CreatePaymentToken connection failure; settling via customer payment token list");
            tokenResponse = await FindVaultedTokenAsync(customerId, cardInput, cancellationToken)
                ?? await RetryCreatePaymentTokenAsync(paymentTokenRequest, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(tokenResponse.Id))
        {
            throw new PaymentException(502, "PayPal did not return a saved payment token id.");
        }

        var tokenCard = tokenResponse.PaymentSource?.Card;
        var setupCard = setupResponse.PaymentSource?.Card;
        var brand = tokenCard?.Brand?.ToString() ?? setupCard?.Brand?.ToString() ?? "UNKNOWN";
        var lastDigits = tokenCard?.LastDigits ?? setupCard?.LastDigits ?? cardInput.Last4;
        var expiry = tokenCard?.Expiry ?? setupCard?.Expiry ?? cardInput.Expiry;
        var name = tokenCard?.Name ?? setupCard?.Name ?? cardInput.Name;

        var saved = new SavedPaymentMethod(buyerId, tokenResponse.Id!, brand, lastDigits, expiry, name);
        _db.SavedPaymentMethods.Add(saved);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Saved payment method {PaymentMethodId} for shopper; brand {Brand}, last digits {LastDigits}, expiry {Expiry}",
            saved.Id, brand, lastDigits, expiry);

        return new SavePaymentMethodResponse
        {
            PaymentMethodId = saved.Id,
            Brand = brand,
            LastDigits = lastDigits,
            Expiry = expiry,
            CardholderName = name
        };
    }

    public async Task<PaymentMethodsResponse> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _db.SavedPaymentMethods
            .AsNoTracking()
            .Where(m => m.BuyerId == buyerId && m.IsActive)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        var response = new PaymentMethodsResponse();
        foreach (var method in methods)
        {
            response.PaymentMethods.Add(new PaymentMethodDto
            {
                PaymentMethodId = method.Id,
                Brand = method.Brand,
                LastDigits = method.LastDigits,
                Expiry = method.Expiry,
                CardholderName = method.CardholderName,
                CreatedAt = method.CreatedAt
            });
        }
        return response;
    }

    public async Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
            m => m.Id == paymentMethodId && m.BuyerId == buyerId && m.IsActive,
            cancellationToken);
        if (saved == null)
        {
            throw new PaymentException(404, "Saved payment method not found.");
        }

        var request = new DeletePaymentTokenRequest { Id = saved.PayPalTokenId };
        try
        {
            await _paypal.Vault.DeletePaymentToken(request, WriteOptions, cancellationToken);
        }
        catch (ApiException<DeletePaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already gone at PayPal; local deactivation below is still required.
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            throw FromVaultError("delete payment token", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "DeletePaymentToken connection failure; checking token state");
            var stillExists = true;
            try
            {
                await _paypal.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = saved.PayPalTokenId }, ReadOptions, cancellationToken);
            }
            catch (ApiException<GetPaymentTokenError> getEx) when (getEx.StatusCode == HttpStatusCode.NotFound)
            {
                stillExists = false;
            }
            catch (Exception getEx)
            {
                _logger.LogWarning(getEx, "Could not settle deletion of payment token {PaymentTokenId}", saved.PayPalTokenId);
            }

            if (stillExists)
            {
                try
                {
                    await _paypal.Vault.DeletePaymentToken(request, WriteOptions, cancellationToken);
                }
                catch (ApiException<DeletePaymentTokenError> delEx) when (delEx.StatusCode == HttpStatusCode.NotFound)
                {
                    stillExists = false;
                }
                catch (ApiException<DeletePaymentTokenError> delEx)
                {
                    throw FromVaultError("delete payment token", delEx);
                }
                catch (SdkConnectionException delEx)
                {
                    throw new PaymentException(502, "PayPal delete token outcome is unknown; retry deletion.", null, delEx);
                }
            }
        }

        saved.Deactivate();
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Removed saved payment method {PaymentMethodId}", paymentMethodId);
    }

    private async Task<DomainOrder?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<OrderPaymentResponse> MapOrderAsync(
        DomainOrder order,
        CancellationToken cancellationToken,
        List<PaymentRefund>? refunds = null)
    {
        refunds ??= await _db.PaymentRefunds.AsNoTracking()
            .Where(r => r.OrderId == order.Id)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        var captured = order.CapturedAmount ?? 0m;
        var refundable = Math.Max(0m, Math.Round(captured - order.RefundedAmount, 2, MidpointRounding.AwayFromZero));

        return new OrderPaymentResponse
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfillmentStatus = order.FulfillmentStatus.ToString(),
            Total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = order.Currency ?? Currency,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.CaptureStatus,
            AuthorizedAmount = order.AuthorizedAmount,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = refundable,
            AuthorizedAt = order.AuthorizedAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            PaymentMethodId = order.PaymentMethodId,
            Refunds = refunds.Select(r => new RefundDto
            {
                RefundId = r.PayPalRefundId ?? string.Empty,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }

    private static RefundOrderResponse MapRefundResponse(DomainOrder order, PaymentRefund refund)
    {
        var captured = order.CapturedAmount ?? 0m;
        return new RefundOrderResponse
        {
            RefundId = refund.PayPalRefundId ?? string.Empty,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            PaymentStatus = order.PaymentStatus.ToString(),
            CapturedAmount = captured,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = Math.Max(0m, Math.Round(captured - order.RefundedAmount, 2, MidpointRounding.AwayFromZero))
        };
    }

    private async Task<PaymentOperation?> AcquireClaimAsync(
        string claimKey,
        string operation,
        int orderId,
        string paypalRequestId,
        CancellationToken cancellationToken)
    {
        var existing = await _db.PaymentOperations.FirstOrDefaultAsync(x => x.Id == claimKey, cancellationToken);
        if (existing != null)
        {
            if (string.Equals(existing.Status, "Unknown", StringComparison.Ordinal))
            {
                return existing;
            }
            return null;
        }

        var claim = new PaymentOperation(claimKey, operation, orderId, paypalRequestId);
        _db.PaymentOperations.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return null;
        }
    }

    private async Task ReleaseClaimAsync(PaymentOperation claim, CancellationToken cancellationToken)
    {
        try
        {
            _db.Entry(claim).State = EntityState.Deleted;
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release payment claim {ClaimKey}", claim.Id);
        }
    }

    private async Task<SdkOrder> CreateOrderWithSettlementAsync(CreateOrderRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await _paypal.Orders.CreateOrder(request, WriteOptions, cancellationToken);
        }
        catch (ApiException<CreateOrderError> ex)
        {
            throw FromCreateOrderError(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "CreateOrder connection failure; retrying with the same PayPal-Request-Id");
            try
            {
                return await _paypal.Orders.CreateOrder(request, WriteOptions, cancellationToken);
            }
            catch (ApiException<CreateOrderError> ex2)
            {
                throw FromCreateOrderError(ex2);
            }
            catch (SdkConnectionException ex2)
            {
                throw new PaymentException(502, "PayPal create order outcome is unknown; retry payment.", null, ex2);
            }
        }
    }

    private async Task<OrderAuthorizeResponse> AuthorizeWithSettlementAsync(
        AuthorizeOrderRequest request,
        string paypalOrderId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _paypal.Orders.AuthorizeOrder(request, WriteOptions, cancellationToken);
        }
        catch (ApiException<AuthorizeOrderError> ex)
        {
            throw FromAuthorizeOrderError(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "AuthorizeOrder connection failure for PayPal order {PayPalOrderId}; settling via GetOrder", paypalOrderId);
            try
            {
                var existing = await _paypal.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, ReadOptions, cancellationToken);
                if (existing.PurchaseUnits?.SelectMany(p => p.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>()).Any(a => !string.IsNullOrWhiteSpace(a.Id)) == true)
                {
                    return new OrderAuthorizeResponse
                    {
                        Id = existing.Id,
                        Status = existing.Status,
                        PurchaseUnits = existing.PurchaseUnits,
                        PaymentSource = null
                    };
                }
            }
            catch (Exception settleEx)
            {
                _logger.LogWarning(settleEx, "Could not settle authorization for PayPal order {PayPalOrderId}", paypalOrderId);
            }

            try
            {
                return await _paypal.Orders.AuthorizeOrder(request, WriteOptions, cancellationToken);
            }
            catch (ApiException<AuthorizeOrderError> ex2)
            {
                throw FromAuthorizeOrderError(ex2);
            }
            catch (SdkConnectionException ex2)
            {
                throw new PaymentException(502, "PayPal authorization outcome is unknown; retry payment or reconcile.", null, ex2);
            }
        }
    }

    private async Task<string> RenewAuthorizationAsync(DomainOrder order, string authorizationId, string paypalRequestIdBase, CancellationToken cancellationToken)
    {
        var request = new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = paypalRequestIdBase + "-reauth-" + ShortHash(authorizationId),
            Prefer = "return=representation",
            Body = new ReauthorizeRequest
            {
                Amount = new Money
                {
                    CurrencyCode = order.Currency ?? Currency,
                    Value = FormatAmount(order.Total())
                }
            }
        };

        try
        {
            var response = await _paypal.Payments.ReauthorizePayment(request, WriteOptions, cancellationToken);
            var renewedId = !string.IsNullOrWhiteSpace(response.Id) ? response.Id! : authorizationId;
            order.MarkAuthorizationRenewed(renewedId, response.Status?.ToString(), ParseDate(response.ExpirationTime));
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Renewed PayPal authorization for order {OrderId}: {AuthorizationId} -> {NewAuthorizationId}", order.Id, authorizationId, renewedId);
            return renewedId;
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            var mapped = FromReauthorizeError(ex);
            throw new PaymentException(
                mapped.StatusCode == 400 || mapped.StatusCode == 422 ? 409 : mapped.StatusCode,
                $"Authorization {authorizationId} for order {order.Id} can no longer be renewed: {mapped.Message}. The operator should cancel the order or ask the shopper to place a new order.",
                mapped.PayPalDebugId,
                ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "ReauthorizePayment connection failure for order {OrderId}; settling via GetAuthorizedPayment", order.Id);
            try
            {
                var existing = await _paypal.Payments.GetAuthorizedPayment(
                    new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                    ReadOptions,
                    cancellationToken);
                var renewedId = !string.IsNullOrWhiteSpace(existing.Id) ? existing.Id! : authorizationId;
                order.MarkAuthorizationRenewed(renewedId, existing.Status?.ToString(), ParseDate(existing.ExpirationTime));
                await _db.SaveChangesAsync(cancellationToken);
                return renewedId;
            }
            catch (Exception settleEx)
            {
                throw new PaymentException(502, "PayPal authorization renewal outcome is unknown; retry fulfilment or reconcile.", null, settleEx);
            }
        }
    }

    private async Task<CapturedPayment> CaptureWithSettlementAsync(DomainOrder order, string authorizationId, string paypalRequestIdBase, CancellationToken cancellationToken)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = paypalRequestIdBase + "-cap-" + ShortHash(authorizationId),
            Prefer = "return=representation",
            Body = new CaptureRequest
            {
                Amount = new Money
                {
                    CurrencyCode = order.Currency ?? Currency,
                    Value = FormatAmount(order.Total())
                },
                FinalCapture = true,
            }
        };

        try
        {
            return await _paypal.Payments.CaptureAuthorizedPayment(request, WriteOptions, cancellationToken);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            throw FromCaptureError(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "CaptureAuthorizedPayment connection failure for order {OrderId}; settling via GetOrder", order.Id);
            try
            {
                var existing = await _paypal.Orders.GetOrder(
                    new GetOrderRequest { Id = order.PayPalOrderId! },
                    ReadOptions,
                    cancellationToken);
                var capture = existing.PurchaseUnits?
                    .SelectMany(p => p.Payments?.Captures ?? Array.Empty<OrdersCapture>())
                    .FirstOrDefault(c => c.Status == CaptureStatus.Completed)
                    ?? existing.PurchaseUnits?
                        .SelectMany(p => p.Payments?.Captures ?? Array.Empty<OrdersCapture>())
                        .FirstOrDefault();

                if (capture != null && !string.IsNullOrWhiteSpace(capture.Id))
                {
                    return new CapturedPayment
                    {
                        Id = capture.Id,
                        Status = capture.Status,
                        Amount = capture.Amount,
                        SellerReceivableBreakdown = capture.SellerReceivableBreakdown
                    };
                }
            }
            catch (Exception settleEx)
            {
                _logger.LogWarning(settleEx, "Could not settle capture for order {OrderId}", order.Id);
            }

            try
            {
                return await _paypal.Payments.CaptureAuthorizedPayment(request, WriteOptions, cancellationToken);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex2)
            {
                throw FromCaptureError(ex2);
            }
            catch (SdkConnectionException ex2)
            {
                throw new PaymentException(502, "PayPal capture outcome is unknown; retry fulfilment or reconcile.", null, ex2);
            }
        }
    }

    private async Task<PaymentAuthorization?> TryGetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            return await _paypal.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                ReadOptions,
                cancellationToken);
        }
        catch (ApiException<GetAuthorizedPaymentError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Refund?> FindRefundOnOrderAsync(string? paypalOrderId, string customId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(paypalOrderId))
        {
            return null;
        }

        try
        {
            var order = await _paypal.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId! }, ReadOptions, cancellationToken);
            return order.PurchaseUnits?
                .SelectMany(p => p.Payments?.Refunds ?? Array.Empty<Refund>())
                .FirstOrDefault(r => string.Equals(r.CustomId, customId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not re-read PayPal order {PayPalOrderId} for refund settlement", paypalOrderId);
            return null;
        }
    }

    private async Task<PaymentTokenResponse?> FindVaultedTokenAsync(string customerId, NormalizedCard cardInput, CancellationToken cancellationToken)
    {
        var page = 1;
        const int pageSize = 5;
        try
        {
            while (page <= 10)
            {
                var response = await _paypal.Vault.ListCustomerPaymentTokens(
                    new ListCustomerPaymentTokensRequest
                    {
                        CustomerId = customerId,
                        Page = page,
                        PageSize = pageSize,
                        TotalRequired = true
                    },
                    ReadOptions,
                    cancellationToken);

                var token = response.PaymentTokens?.FirstOrDefault(t =>
                    t.PaymentSource?.Card != null
                    && string.Equals(t.PaymentSource.Card.LastDigits, cardInput.Last4, StringComparison.Ordinal)
                    && string.Equals(t.PaymentSource.Card.Expiry, cardInput.Expiry, StringComparison.Ordinal));
                if (token != null)
                {
                    return token;
                }

                var totalPages = response.TotalPages ?? 0;
                if (response.PaymentTokens == null || response.PaymentTokens.Count == 0 || totalPages <= page)
                {
                    break;
                }
                page++;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not list customer payment tokens to settle vaulting");
        }
        return null;
    }

    private async Task<PaymentTokenResponse> RetryCreatePaymentTokenAsync(
        CreatePaymentTokenRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _paypal.Vault.CreatePaymentToken(request, WriteOptions, cancellationToken);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            throw FromVaultError("create payment token", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PaymentException(502, "PayPal create payment token outcome is unknown; retry saving the card.", null, ex);
        }
    }

    private static bool HasCardInput(CardDetailsRequest request)
    {
        var card = request.Card;
        return !string.IsNullOrWhiteSpace(card?.Number)
            || !string.IsNullOrWhiteSpace(card?.Expiry)
            || !string.IsNullOrWhiteSpace(request.Number)
            || !string.IsNullOrWhiteSpace(request.Expiry);
    }

    private static NormalizedCard BuildCardInput(CardDetailsRequest request)
    {
        var nested = request.Card;
        var number = nested?.Number ?? nested?.CardNumber ?? request.Number ?? request.CardNumber;
        var expiry = nested?.Expiry ?? nested?.Expiration ?? nested?.ExpirationDate ?? request.Expiry ?? request.Expiration ?? request.ExpirationDate;
        var cvv = nested?.SecurityCode ?? nested?.Cvv ?? nested?.Cvc ?? request.SecurityCode ?? request.Cvv ?? request.Cvc;
        var name = nested?.Name ?? nested?.CardholderName ?? request.Name ?? request.CardholderName;
        var billing = nested?.BillingAddress ?? request.BillingAddress;

        if (string.IsNullOrWhiteSpace(number) || string.IsNullOrWhiteSpace(expiry))
        {
            throw new PaymentException(400, "Card number and expiry are required.");
        }

        var digits = new string(number.Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            throw new PaymentException(400, "Card number is invalid.");
        }

        if (string.IsNullOrWhiteSpace(cvv) || cvv.Length < 3 || cvv.Length > 4 || !cvv.All(char.IsDigit))
        {
            throw new PaymentException(400, "Card security code is invalid.");
        }

        var normalizedExpiry = NormalizeExpiry(expiry);
        var normalizedName = string.IsNullOrWhiteSpace(name) ? "eShop Shopper" : name.Trim();
        var address = new SdkAddress
        {
            CountryCode = FirstNonEmpty(billing?.CountryCode, billing?.Country)?.ToUpperInvariant() ?? "US",
            AddressLine1 = FirstNonEmpty(billing?.AddressLine1, billing?.Street) ?? "1 Test Street",
            AddressLine2 = billing?.AddressLine2,
            AdminArea1 = FirstNonEmpty(billing?.AdminArea1, billing?.State) ?? "CA",
            AdminArea2 = FirstNonEmpty(billing?.AdminArea2, billing?.City) ?? "San Jose",
            PostalCode = FirstNonEmpty(billing?.PostalCode, billing?.ZipCode) ?? "95131"
        };

        return new NormalizedCard
        {
            Number = digits,
            Expiry = normalizedExpiry,
            SecurityCode = cvv,
            Name = normalizedName,
            BillingAddress = address,
            Last4 = digits[^4..]
        };
    }

    private static CardRequest ToSdkCardRequest(NormalizedCard card)
    {
        return new CardRequest
        {
            Name = card.Name,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = card.BillingAddress
        };
    }

    private static string NormalizeExpiry(string expiry)
    {
        expiry = expiry.Trim();
        if (DateTime.TryParseExact(expiry, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var yyyymm))
        {
            return yyyymm.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
        if (DateTime.TryParseExact(expiry, "MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var mmyyyy))
        {
            return mmyyyy.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
        if (DateTime.TryParseExact(expiry, "MM/yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var mmyy))
        {
            return mmyy.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
        if (DateTime.TryParseExact(expiry, "yyyy/MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var yyyymmSlash))
        {
            return yyyymmSlash.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
        throw new PaymentException(400, "Card expiry must be in YYYY-MM format (or MM/YY).");
    }

    private static Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address BuildDomainAddress(ShippingAddressRequest? input)
    {
        return new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address(
            FirstNonEmpty(input?.Street, input?.AddressLine1) ?? "1 Test Street",
            FirstNonEmpty(input?.City) ?? "San Jose",
            FirstNonEmpty(input?.State) ?? "CA",
            FirstNonEmpty(input?.Country, input?.CountryCode) ?? "US",
            FirstNonEmpty(input?.ZipCode, input?.PostalCode) ?? "95131");
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }

    private static string FormatAmount(decimal amount)
    {
        return Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static decimal? ParseMoney(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string FormatPayPalDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private string BuildWebUrl(string relativePath)
    {
        var webBase = _configuration["baseUrls:webBase"] ?? "https://localhost:5001/";
        return webBase.TrimEnd('/') + "/" + relativePath.TrimStart('/');
    }

    private static string BuildCustomId(int orderId) => $"ES-{orderId}";
    private static string BuildUniqueInvoiceId(int orderId, int attempt) => $"eshop-{orderId}-{attempt}-{ShortHash(Guid.NewGuid().ToString("N"))}";

    private static void AddPayPalReference(Dictionary<string, int> map, string? reference, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(reference))
        {
            map[reference!] = orderId;
        }
    }

    private static string StableCustomerId(string buyerId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(buyerId));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..32];
    }

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..16];
    }

    private static string Truncate(string? value, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static int MapStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is 401 or 403) return 502;
        if (code >= 400 && code < 500) return code;
        return 502;
    }

    private static string DescribePayPalError(PayPalServerSdk.Models.Error error)
    {
        var details = error.Details?
            .Select(d => string.Join(" ", new[] { d.Field, d.Issue, d.Description }.Where(v => !string.IsNullOrWhiteSpace(v))))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();
        var detailText = details != null && details.Count > 0 ? $" [{string.Join("; ", details)}]" : string.Empty;
        return $"{error.Name}: {error.Message}{detailText}";
    }

    private static string DescribePayPalError(ErrorPaymentMethodTokens error)
    {
        var details = error.Details?
            .Select(d => string.Join(" ", new[] { d.Field, d.Issue, d.Description }.Where(v => !string.IsNullOrWhiteSpace(v))))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();
        var detailText = details != null && details.Count > 0 ? $" [{string.Join("; ", details)}]" : string.Empty;
        return $"{error.Name}: {error.Message}{detailText}";
    }

    private static PaymentException FromCreateOrderError(ApiException<CreateOrderError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal create order failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal create order failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), "PayPal create order failed.", null, ex);
    }

    private static PaymentException FromAuthorizeOrderError(ApiException<AuthorizeOrderError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal authorization failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal authorization failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), "PayPal authorization failed.", null, ex);
    }

    private static PaymentException FromCaptureError(ApiException<CaptureAuthorizedPaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal capture failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal capture failed: {Truncate(noContent.ReadAsString())}", null, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal capture failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), "PayPal capture failed.", null, ex);
    }

    private static PaymentException FromReauthorizeError(ApiException<ReauthorizePaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal reauthorization failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal reauthorization failed: {Truncate(noContent.ReadAsString())}", null, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal reauthorization failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), "PayPal reauthorization failed.", null, ex);
    }

    private static PaymentException FromVoidError(ApiException<VoidPaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal void failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal void failed: {Truncate(noContent.ReadAsString())}", null, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal void failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), "PayPal void failed.", null, ex);
    }

    private static PaymentException FromRefundError(ApiException<RefundCapturedPaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal refund failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal refund failed: {Truncate(noContent.ReadAsString())}", null, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal refund failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), "PayPal refund failed.", null, ex);
    }

    private static PaymentException FromVaultError(string operation, ApiException<CreateSetupTokenError> ex)
    {
        if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed.", null, ex);
    }

    private static PaymentException FromVaultError(string operation, ApiException<CreatePaymentTokenError> ex)
    {
        if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed.", null, ex);
    }

    private static PaymentException FromVaultError(string operation, ApiException<DeletePaymentTokenError> ex)
    {
        if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed: {DescribePayPalError(error)}", error.DebugId, ex);
        }
        if (ex.Error.TryGetRawError(out var raw))
        {
            return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed: {Truncate(raw.ReadAsString())}", null, ex);
        }
        return new PaymentException(MapStatus(ex.StatusCode), $"PayPal {operation} failed.", null, ex);
    }

    private sealed class NormalizedCard
    {
        public string Number { get; init; } = string.Empty;
        public string Expiry { get; init; } = string.Empty;
        public string SecurityCode { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public SdkAddress BillingAddress { get; init; } = null!;
        public string Last4 { get; init; } = string.Empty;
    }
}
