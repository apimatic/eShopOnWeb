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
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalOrder = PayPalServerSdk.Models.Order;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using EshopOrderItem = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderItem;
using EshopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentWorkflowService
{
    private const int MaxPages = 500;
    private const int MaxWindows = 400;
    private const int PageSize = 500;
    private const int WindowDays = 30;
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> RefundLocks = new();

    private readonly CatalogContext _db;
    private readonly PayPalService _payPal;
    private readonly ILogger<PaymentWorkflowService> _logger;

    public PaymentWorkflowService(CatalogContext db, PayPalService payPal, ILogger<PaymentWorkflowService> logger)
    {
        _db = db;
        _payPal = payPal;
        _logger = logger;
    }

    public async Task<PlaceOrderResponse> PlaceOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PayPalException("Caller identity is missing.", 401);
        }
        if (request.Items is null || request.Items.Count == 0)
        {
            throw new PayPalException("At least one order item is required.", 400);
        }
        if (request.Items.Any(i => i.Quantity <= 0))
        {
            throw new PayPalException("Item quantities must be positive.", 400);
        }

        var grouped = request.Items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new { CatalogItemId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .ToList();
        var ids = grouped.Select(g => g.CatalogItemId).ToArray();
        var catalogItems = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken);
        var missing = ids.Except(catalogItems.Select(c => c.Id)).ToArray();
        if (missing.Length > 0)
        {
            throw new PayPalException($"Catalog item(s) not found: {string.Join(", ", missing)}.", 404);
        }

        var items = new List<EshopOrderItem>();
        foreach (var line in grouped)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri) ? "eCatalog-item-default.png" : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            items.Add(new EshopOrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var shipping = request.ShippingAddress;
        var address = new EshopAddress(
            string.IsNullOrWhiteSpace(shipping?.Street) ? "123 Main St." : shipping!.Street!,
            string.IsNullOrWhiteSpace(shipping?.City) ? "Kent" : shipping!.City!,
            string.IsNullOrWhiteSpace(shipping?.State) ? "OH" : shipping!.State!,
            string.IsNullOrWhiteSpace(shipping?.Country) ? "United States" : shipping!.Country!,
            string.IsNullOrWhiteSpace(shipping?.ZipCode) ? "44240" : shipping!.ZipCode!);

        var order = new EshopOrder(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        var payment = new PaymentRecord(order.Id, _payPal.Currency, order.Total());
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Placed order {OrderId} for buyer {BuyerId} total {Total} {Currency}", order.Id, buyerId, order.Total(), _payPal.Currency);

        return new PlaceOrderResponse
        {
            OrderId = order.Id,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            Total = order.Total(),
            Currency = _payPal.Currency,
            OrderDate = order.OrderDate,
            Items = order.OrderItems.Select(MapOrderItem).ToList()
        };
    }

    public async Task<PaymentStateResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(orderId, buyerId, cancellationToken);
        if (order is null)
        {
            throw new PayPalException("Order not found.", 404);
        }

        var existingPayment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (order.PaymentStatus is OrderPaymentStatus.Authorized or OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            return await BuildPaymentStateAsync(order, existingPayment, cancellationToken);
        }
        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PayPalException("Order is cancelled and cannot be paid.", 409);
        }

        var hasCardInput = HasCardInput(request.Card, request.Name, request.Number, request.Expiry, request.SecurityCode, request.Cvv, request.BillingAddress);
        if (request.PaymentMethodId.HasValue && hasCardInput)
        {
            throw new PayPalException("Provide either card details or paymentMethodId, not both.", 400);
        }
        if (!request.PaymentMethodId.HasValue && !hasCardInput)
        {
            throw new PayPalException("Card details or a saved paymentMethodId are required.", 400);
        }

        PaymentSource paymentSource;
        if (request.PaymentMethodId.HasValue)
        {
            var savedCard = await _db.SavedCards.FirstOrDefaultAsync(
                c => c.Id == request.PaymentMethodId.Value && c.BuyerId == buyerId && !c.IsDeleted, cancellationToken);
            if (savedCard is null)
            {
                throw new PayPalException("Saved payment method not found.", 404);
            }

            paymentSource = new PaymentSource
            {
                Card = new CardRequest
                {
                    VaultId = savedCard.VaultId,
                    StoredCredential = new CardStoredCredential
                    {
                        PaymentInitiator = PaymentInitiator.Customer,
                        PaymentType = StoredPaymentSourcePaymentType.OneTime,
                        Usage = StoredPaymentSourceUsageType.Subsequent
                    }
                }
            };
        }
        else
        {
            var card = BuildCardRequest(request.Card, request.Name, request.Number, request.Expiry, request.SecurityCode, request.Cvv, request.BillingAddress);
            paymentSource = new PaymentSource { Card = card };
        }

        var claimId = $"pay:{orderId}";
        if (!await TryClaimAsync(claimId, "pay", orderId.ToString(CultureInfo.InvariantCulture), cancellationToken))
        {
            var paymentNow = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (paymentNow?.AuthorizationId is not null)
            {
                return await BuildPaymentStateAsync(order, paymentNow, cancellationToken);
            }
            throw new PayPalException("A payment for this order is already in progress.", 409);
        }

        try
        {
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment is null)
            {
                payment = new PaymentRecord(orderId, _payPal.Currency, order.Total());
                _db.Payments.Add(payment);
                await _db.SaveChangesAsync(cancellationToken);
            }

            PayPalOrder created;
            try
            {
                created = await _payPal.CreateOrderAsync(orderId, order.Total(), payment.Currency, payment.ProviderReference, paymentSource, cancellationToken);
            }
            catch (PayPalException ex) when (ex.OutcomeUnknown)
            {
                _logger.LogWarning(ex, "CreateOrder outcome unknown for order {OrderId}; settling by resending with the same provider request id", orderId);
                created = await _payPal.CreateOrderAsync(orderId, order.Total(), payment.Currency, payment.ProviderReference, paymentSource, cancellationToken);
            }

            if (created.Status == OrderStatus.PayerActionRequired)
            {
                throw new PayPalException("PayPal requires payer action (browser challenge) to authorize this payment; browser approval is not supported.", 422);
            }

            var authorization = ExtractAuthorization(created.PurchaseUnits);
            if (authorization?.Id is null && created.Id is not null &&
                created.Status is not null &&
                (created.Status == OrderStatus.Created || created.Status == OrderStatus.Approved || created.Status == OrderStatus.Saved))
            {
                OrderAuthorizeResponse authorizeResponse;
                try
                {
                    authorizeResponse = await _payPal.AuthorizeOrderAsync(orderId, created.Id, payment.ProviderReference, paymentSource, cancellationToken);
                }
                catch (PayPalException ex) when (ex.OutcomeUnknown)
                {
                    _logger.LogWarning(ex, "AuthorizeOrder outcome unknown for order {OrderId}; settling by resending with the same provider request id", orderId);
                    authorizeResponse = await _payPal.AuthorizeOrderAsync(orderId, created.Id, payment.ProviderReference, paymentSource, cancellationToken);
                }
                if (authorizeResponse.Status == OrderStatus.PayerActionRequired)
                {
                    throw new PayPalException("PayPal requires payer action (browser challenge) to authorize this payment; browser approval is not supported.", 422);
                }
                authorization = ExtractAuthorization(authorizeResponse.PurchaseUnits);
            }

            if (authorization?.Id is null)
            {
                throw new PayPalException($"PayPal did not return an authorization for order {orderId} (status {created.Status}).", 502);
            }

            payment.SetAuthorization(created.Id, authorization.Id, authorization.Status?.ToString() ?? "CREATED", ParseDate(authorization.ExpirationTime));
            order.MarkPaymentAuthorized();
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Authorized order {OrderId}: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, status {Status}",
                orderId, created.Id, authorization.Id, authorization.Status);

            return await BuildPaymentStateAsync(order, payment, cancellationToken);
        }
        catch (PayPalException)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw;
        }
    }

    public async Task<PaymentStateResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(orderId, null, cancellationToken);
        if (order is null)
        {
            throw new PayPalException("Order not found.", 404);
        }

        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            return await BuildPaymentStateAsync(order, payment, cancellationToken);
        }
        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PayPalException("Order is cancelled and cannot be fulfilled.", 409);
        }
        if (order.PaymentStatus != OrderPaymentStatus.Authorized || payment?.AuthorizationId is null)
        {
            throw new PayPalException("Order must be paid/authorized before it can be fulfilled.", 409);
        }

        var claimId = $"fulfil:{orderId}";
        if (!await TryClaimAsync(claimId, "fulfil", orderId.ToString(CultureInfo.InvariantCulture), cancellationToken))
        {
            var paymentNow = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (paymentNow?.CaptureId is not null)
            {
                return await BuildPaymentStateAsync(order, paymentNow, cancellationToken);
            }
            throw new PayPalException("A fulfilment for this order is already in progress.", 409);
        }

        try
        {
            payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment?.AuthorizationId is null)
            {
                throw new PayPalException("Order has no PayPal authorization to capture.", 409);
            }

            var authorizationInfo = await TryGetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
            if (authorizationInfo?.Status == AuthorizationStatus.Voided || authorizationInfo?.Status == AuthorizationStatus.Denied)
            {
                throw new PayPalException($"Authorization {payment.AuthorizationId} for order {orderId} is {authorizationInfo.Status} and cannot be captured. The operator must cancel order {orderId} and have the shopper create and pay a new order.", 409);
            }
            if (authorizationInfo?.Status == AuthorizationStatus.Captured || authorizationInfo?.Status == AuthorizationStatus.PartiallyCaptured)
            {
                if (await TrySettleCaptureAsync(order, payment, claimId, cancellationToken))
                {
                    return await BuildPaymentStateAsync(order, payment, cancellationToken);
                }
                throw new PayPalException($"Authorization {payment.AuthorizationId} for order {orderId} is already {authorizationInfo.Status} but the capture could not be reconciled from PayPal. Reconcile the order before taking another action.", 409);
            }

            var expiresAt = ParseDate(authorizationInfo?.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            if (expiresAt.HasValue && expiresAt.Value <= DateTimeOffset.UtcNow)
            {
                await ReauthorizeAsync(order, payment, cancellationToken);
            }

            CapturedPayment captured;
            var reauthorized = false;
            try
            {
                captured = await _payPal.CaptureAuthorizedPaymentAsync(orderId, payment.AuthorizationId!, order.Total(), payment.Currency, payment.ProviderReference, cancellationToken);
            }
            catch (PayPalException ex) when (!reauthorized && IsAuthorizationStale(ex))
            {
                await ReauthorizeAsync(order, payment, cancellationToken);
                reauthorized = true;
                captured = await _payPal.CaptureAuthorizedPaymentAsync(orderId, payment.AuthorizationId!, order.Total(), payment.Currency, payment.ProviderReference, cancellationToken);
            }
            catch (PayPalException ex) when (ex.OutcomeUnknown)
            {
                _logger.LogWarning(ex, "Capture outcome unknown for order {OrderId}; attempting to settle from PayPal", orderId);
                if (await TrySettleCaptureAsync(order, payment, claimId, cancellationToken))
                {
                    return await BuildPaymentStateAsync(order, payment, cancellationToken);
                }
                throw;
            }

            if (captured.Status == CaptureStatus.Declined || captured.Status == CaptureStatus.Failed)
            {
                throw new PayPalException($"PayPal declined the capture for order {orderId} (status {captured.Status}).", 409);
            }

            var capturedAmount = ParseMoney(captured.Amount?.Value) ?? order.Total();
            var fee = ParseMoney(captured.SellerReceivableBreakdown?.PaypalFee?.Value);
            var net = ParseMoney(captured.SellerReceivableBreakdown?.NetAmount?.Value);
            if (captured.Id is null)
            {
                throw new PayPalException("PayPal returned a capture without an id.", 502);
            }

            payment.SetCapture(captured.Id, captured.Status?.ToString() ?? "COMPLETED", capturedAmount, fee, net);
            order.MarkCaptured();
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Fulfilled order {OrderId}: capture {CaptureId}, captured {CapturedAmount}, fee {Fee}, net {Net}",
                orderId, captured.Id, capturedAmount, fee, net);

            return await BuildPaymentStateAsync(order, payment, cancellationToken);
        }
        catch (PayPalException)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw;
        }
    }

    public async Task<PaymentStateResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(orderId, null, cancellationToken);
        if (order is null)
        {
            throw new PayPalException("Order not found.", 404);
        }

        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            return await BuildPaymentStateAsync(order, payment, cancellationToken);
        }
        if (order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            throw new PayPalException("Order has already been fulfilled/captured and cannot be cancelled; use the refunds endpoint instead.", 409);
        }
        if (order.PaymentStatus == OrderPaymentStatus.AwaitingPayment || payment?.AuthorizationId is null)
        {
            order.MarkCancelled();
            await _db.SaveChangesAsync(cancellationToken);
            return await BuildPaymentStateAsync(order, payment, cancellationToken);
        }

        var claimId = $"cancel:{orderId}";
        if (!await TryClaimAsync(claimId, "cancel", orderId.ToString(CultureInfo.InvariantCulture), cancellationToken))
        {
            var orderNow = await GetOrderAsync(orderId, null, cancellationToken);
            var paymentNow = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (orderNow?.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                return await BuildPaymentStateAsync(orderNow, paymentNow, cancellationToken);
            }
            throw new PayPalException("A cancellation for this order is already in progress.", 409);
        }

        try
        {
            payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment?.AuthorizationId is null)
            {
                order.MarkCancelled();
                await CompleteClaimAsync(claimId, cancellationToken);
                await _db.SaveChangesAsync(cancellationToken);
                return await BuildPaymentStateAsync(order, payment, cancellationToken);
            }

            PaymentAuthorization voided;
            try
            {
                voided = await _payPal.VoidPaymentAsync(orderId, payment.AuthorizationId, payment.ProviderReference, cancellationToken);
            }
            catch (PayPalException ex) when (ex.OutcomeUnknown)
            {
                var settled = await TrySettleVoidAsync(payment, cancellationToken);
                if (!settled)
                {
                    throw;
                }
                voided = new PaymentAuthorization { Id = payment.AuthorizationId, Status = AuthorizationStatus.Voided };
            }

            payment.SetAuthorizationStatus(voided.Status?.ToString() ?? "VOIDED");
            payment.MarkCancelled(voided.Status?.ToString() ?? "VOIDED");
            order.MarkCancelled();
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Cancelled order {OrderId}: authorization {AuthorizationId} status {Status}", orderId, payment.AuthorizationId, voided.Status);
            return await BuildPaymentStateAsync(order, payment, cancellationToken);
        }
        catch (PayPalException)
        {
            await ReleaseClaimAsync(claimId, cancellationToken);
            throw;
        }
    }

    public async Task<RefundResponse> RefundOrderAsync(string buyerId, bool isAdmin, int orderId, RefundOrderRequest request, string? headerIdempotencyKey, CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(orderId, null, cancellationToken);
        if (order is null || (!isAdmin && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)))
        {
            throw new PayPalException("Order not found.", 404);
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? headerIdempotencyKey : request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PayPalException("An idempotency key is required (body idempotencyKey or Idempotency-Key header).", 400);
        }
        if (idempotencyKey.Length > 200)
        {
            throw new PayPalException("Idempotency key must be 200 characters or fewer.", 400);
        }

        var orderLock = RefundLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment is null || payment.CaptureId is null || order.PaymentStatus is not (OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded))
            {
                throw new PayPalException("Order has not been fulfilled/captured and cannot be refunded.", 409);
            }

            var existingRefund = await _db.Refunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
            if (existingRefund is not null)
            {
                return BuildRefundResponse(order, payment, existingRefund);
            }

            var keyHash = ShortHash(idempotencyKey);
            var claimId = $"refund:{orderId}:{keyHash}";
            if (!await TryClaimAsync(claimId, "refund", orderId.ToString(CultureInfo.InvariantCulture), cancellationToken))
            {
                existingRefund = await _db.Refunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
                if (existingRefund is not null)
                {
                    return BuildRefundResponse(order, payment, existingRefund);
                }
                throw new PayPalException("A refund with this idempotency key is already in progress.", 409);
            }

            try
            {
                payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
                if (payment?.CaptureId is null)
                {
                    throw new PayPalException("Order has no captured payment to refund.", 409);
                }

                var remaining = payment.CapturedAmount - payment.RefundedAmount;
                if (remaining <= 0)
                {
                    throw new PayPalException("Order has already been fully refunded.", 409);
                }

                var amount = request.Amount ?? remaining;
                if (amount <= 0)
                {
                    throw new PayPalException("Refund amount must be positive.", 400);
                }
                if (amount > remaining)
                {
                    throw new PayPalException($"Refund amount {PayPalService.FormatAmount(amount)} exceeds the remaining refundable amount {PayPalService.FormatAmount(remaining)}.", 400);
                }

                var customId = $"ESHOPR-{payment.ProviderReference}-{keyHash}";
                var providerRequestId = $"eshop-refund-{payment.ProviderReference}-{keyHash}";
                var refundRecord = new RefundRecord(orderId, idempotencyKey, customId, amount, payment.Currency);

                PayPalServerSdk.Models.Refund refund;
                try
                {
                    refund = await _payPal.RefundCapturedPaymentAsync(payment.CaptureId, amount, payment.Currency, customId, providerRequestId, payment.ProviderReference, cancellationToken);
                }
                catch (PayPalException ex) when (ex.OutcomeUnknown)
                {
                    _logger.LogWarning(ex, "Refund outcome unknown for order {OrderId}; attempting to settle from PayPal", orderId);
                    var settled = await TrySettleRefundAsync(payment, customId, cancellationToken);
                    if (settled is not null)
                    {
                        refund = settled;
                    }
                    else
                    {
                        throw;
                    }
                }

                if (string.IsNullOrWhiteSpace(refund.Id))
                {
                    throw new PayPalException("PayPal returned a refund without an id.", 502);
                }

                refundRecord.Complete(refund.Id, refund.Status?.ToString() ?? "COMPLETED");
                _db.Refunds.Add(refundRecord);
                payment.RecordRefund(amount, refund.Status?.ToString());
                order.ApplyRefund(payment.RefundedAmount, payment.CapturedAmount);
                await CompleteClaimAsync(claimId, cancellationToken);
                await _db.SaveChangesAsync(cancellationToken);

                _logger.LogInformation("Refunded order {OrderId}: refund {RefundId} amount {Amount} {Currency} status {Status}",
                    orderId, refund.Id, amount, payment.Currency, refund.Status);

                return BuildRefundResponse(order, payment, refundRecord);
            }
            catch (PayPalException)
            {
                await ReleaseClaimAsync(claimId, cancellationToken);
                throw;
            }
        }
        finally
        {
            orderLock.Release();
        }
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
        var payments = await _db.Payments.Where(p => orderIds.Contains(p.OrderId)).ToListAsync(cancellationToken);
        var refunds = await _db.Refunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(cancellationToken);

        var response = new MyOrdersResponse();
        foreach (var order in orders)
        {
            var payment = payments.FirstOrDefault(p => p.OrderId == order.Id);
            var orderRefunds = refunds.Where(r => r.OrderId == order.Id).OrderBy(r => r.CreatedAt).ToList();
            response.Orders.Add(MapOrderSummary(order, payment, orderRefunds));
        }
        return response;
    }

    public async Task<SaveCardResponse> SaveCardAsync(string buyerId, SaveCardRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PayPalException("Caller identity is missing.", 401);
        }

        var card = BuildCardRequest(request.Card, request.Name, request.Number, request.Expiry, request.SecurityCode, request.Cvv, request.BillingAddress);
        var tokenCard = new PaymentTokenRequestCard
        {
            Name = card.Name,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            Brand = DetectCardBrand(card.Number),
            BillingAddress = card.BillingAddress
        };

        var customerId = SanitizeCustomerId(buyerId);
        var providerRequestId = $"eshop-save-{ShortHash($"{buyerId}|{card.Number}|{card.Expiry}|{card.Name}")}";
        PaymentTokenResponse response;
        try
        {
            response = await _payPal.CreatePaymentTokenAsync(customerId, tokenCard, providerRequestId, cancellationToken);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning(ex, "CreatePaymentToken outcome unknown for buyer {BuyerId}; settling by resending with the same provider request id", buyerId);
            response = await _payPal.CreatePaymentTokenAsync(customerId, tokenCard, providerRequestId, cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PayPalException("PayPal did not return a saved-card identifier (the card may require payer approval).", 502);
        }

        var cardInfo = response.PaymentSource?.Card;
        var last4 = cardInfo?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4) && card.Number is not null && card.Number.Length >= 4)
        {
            last4 = card.Number[^4..];
        }
        var brand = cardInfo?.Brand?.ToString();
        var expiry = cardInfo?.Expiry ?? card.Expiry;
        var name = cardInfo?.Name ?? card.Name;

        var existing = await _db.SavedCards.FirstOrDefaultAsync(c => c.VaultId == response.Id, cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PayPalException("Saved payment method belongs to another shopper.", 409);
            }
            if (existing.IsDeleted)
            {
                existing.Reactivate(brand, last4, expiry, name);
                await _db.SaveChangesAsync(cancellationToken);
            }
            return new SaveCardResponse
            {
                PaymentMethodId = existing.Id,
                Brand = existing.Brand,
                Last4 = existing.Last4,
                Expiry = existing.Expiry,
                Name = existing.CardholderName,
                CreatedAt = existing.CreatedAt
            };
        }

        var saved = new SavedCard(
            buyerId,
            response.Id,
            brand,
            last4,
            expiry,
            name);
        _db.SavedCards.Add(saved);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Saved card {PaymentMethodId} for buyer {BuyerId}: brand {Brand} last4 {Last4}", saved.Id, buyerId, saved.Brand, saved.Last4);

        return new SaveCardResponse
        {
            PaymentMethodId = saved.Id,
            Brand = saved.Brand,
            Last4 = saved.Last4,
            Expiry = saved.Expiry,
            Name = saved.CardholderName,
            CreatedAt = saved.CreatedAt
        };
    }

    public async Task<PaymentMethodsResponse> ListCardsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var cards = await _db.SavedCards
            .Where(c => c.BuyerId == buyerId && !c.IsDeleted)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        return new PaymentMethodsResponse
        {
            PaymentMethods = cards.Select(c => new SavedCardDto
            {
                PaymentMethodId = c.Id,
                Brand = c.Brand,
                Last4 = c.Last4,
                Expiry = c.Expiry,
                Name = c.CardholderName,
                CreatedAt = c.CreatedAt
            }).ToList()
        };
    }

    public async Task<DeletePaymentMethodResponse> DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var saved = await _db.SavedCards.FirstOrDefaultAsync(
            c => c.Id == paymentMethodId && c.BuyerId == buyerId && !c.IsDeleted, cancellationToken);
        if (saved is null)
        {
            throw new PayPalException("Saved payment method not found.", 404);
        }

        try
        {
            await _payPal.DeletePaymentTokenAsync(saved.VaultId, cancellationToken);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning(ex, "DeletePaymentToken outcome unknown for payment method {PaymentMethodId}; checking provider state", paymentMethodId);
            var token = await _payPal.GetPaymentTokenAsync(saved.VaultId, cancellationToken);
            if (token is not null)
            {
                throw;
            }
        }
        catch (PayPalException ex) when (ex.StatusCode == 404)
        {
            // already gone at PayPal
        }

        saved.MarkDeleted();
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted saved card {PaymentMethodId} for buyer {BuyerId}", paymentMethodId, buyerId);

        return new DeletePaymentMethodResponse { PaymentMethodId = paymentMethodId, Status = "Deleted" };
    }

    public async Task<ReconciliationResponse> ReconcileAsync(string fromText, string toText, CancellationToken cancellationToken)
    {
        if (!DateTimeOffset.TryParse(fromText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var from) ||
            !DateTimeOffset.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var to))
        {
            throw new PayPalException("from and to must be ISO-8601 date-times.", 400);
        }

        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (toUtc < fromUtc)
        {
            throw new PayPalException("to must be greater than or equal to from.", 400);
        }

        var orders = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);
        var payments = await _db.Payments.ToListAsync(cancellationToken);
        var refunds = await _db.Refunds.ToListAsync(cancellationToken);

        var paymentByOrder = payments.ToDictionary(p => p.OrderId);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());
        var orderById = orders.ToDictionary(o => o.Id);
        var idToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        var referenceToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in payments)
        {
            AddId(idToOrder, p.PayPalOrderId, p.OrderId);
            AddId(idToOrder, p.AuthorizationId, p.OrderId);
            AddId(idToOrder, p.CaptureId, p.OrderId);
            AddId(referenceToOrder, p.ProviderReference, p.OrderId);
        }
        foreach (var r in refunds)
        {
            AddId(idToOrder, r.PayPalRefundId, r.OrderId);
        }

        var transactions = new List<PayPalServerSdk.Models.TransactionDetails>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pagesRetrieved = 0;
        var windowsProcessed = 0;
        var truncated = false;

        var cursor = fromUtc;
        var effectiveTo = toUtc <= fromUtc ? fromUtc.AddSeconds(1) : toUtc;
        var noDataAvailable = false;
        while (cursor < effectiveTo)
        {
            if (windowsProcessed >= MaxWindows)
            {
                truncated = true;
                break;
            }

            var windowEnd = cursor.AddDays(WindowDays);
            if (windowEnd > effectiveTo)
            {
                windowEnd = effectiveTo;
            }
            var windowCounted = false;

            var page = 1;
            while (true)
            {
                if (pagesRetrieved >= MaxPages)
                {
                    truncated = true;
                    break;
                }

                SearchResponse response;
                try
                {
                    response = await _payPal.SearchTransactionsAsync(FormatQueryDate(cursor), FormatQueryDate(windowEnd), page, PageSize, cancellationToken);
                }
                catch (PayPalException ex) when (IsStartDateUnavailable(ex))
                {
                    var available = await FindAvailableStartAsync(cursor, effectiveTo, cancellationToken);
                    if (available is null || available.Value >= effectiveTo)
                    {
                        noDataAvailable = true;
                        break;
                    }
                    cursor = available.Value;
                    windowEnd = cursor.AddDays(WindowDays);
                    if (windowEnd > effectiveTo)
                    {
                        windowEnd = effectiveTo;
                    }
                    page = 1;
                    continue;
                }

                if (!windowCounted)
                {
                    windowsProcessed++;
                    windowCounted = true;
                }
                pagesRetrieved++;
                var details = response.TransactionDetails;
                if (details is not null)
                {
                    foreach (var detail in details)
                    {
                        var info = detail.TransactionInfo;
                        var dedupeKey = $"{info?.TransactionId}|{info?.TransactionEventCode}|{info?.TransactionInitiationDate}|{info?.TransactionAmount?.Value}|{info?.TransactionAmount?.CurrencyCode}";
                        if (seen.Add(dedupeKey))
                        {
                            transactions.Add(detail);
                        }
                    }
                }

                var itemCount = details?.Count ?? 0;
                if (itemCount == 0)
                {
                    break;
                }
                if (response.TotalPages.HasValue)
                {
                    if (page >= response.TotalPages.Value)
                    {
                        break;
                    }
                }
                else if (itemCount < PageSize)
                {
                    break;
                }
                page++;
            }

            if (noDataAvailable || truncated || windowEnd >= effectiveTo)
            {
                break;
            }
            cursor = windowEnd;
        }

        var responseDto = new ReconciliationResponse
        {
            From = fromUtc.ToString("O", CultureInfo.InvariantCulture),
            To = toUtc.ToString("O", CultureInfo.InvariantCulture),
            Truncated = truncated,
            PagesRetrieved = pagesRetrieved,
            WindowsProcessed = windowsProcessed
        };

        var matchedOrderIds = new HashSet<int>();
        var matchedTransactionIdsByOrder = new Dictionary<int, List<string>>();
        foreach (var detail in transactions)
        {
            var info = detail.TransactionInfo;
            var orderId = MatchOrderId(info, idToOrder, referenceToOrder, orderById);
            var dto = new ReconciliationTransactionDto
            {
                TransactionId = info?.TransactionId,
                PaypalReferenceId = info?.PaypalReferenceId,
                PaypalReferenceIdType = info?.PaypalReferenceIdType?.ToString(),
                EventCode = info?.TransactionEventCode,
                Status = info?.TransactionStatus,
                TransactionDate = info?.TransactionInitiationDate,
                Amount = ParseMoney(info?.TransactionAmount?.Value),
                Currency = info?.TransactionAmount?.CurrencyCode,
                FeeAmount = ParseMoney(info?.FeeAmount?.Value),
                InvoiceId = info?.InvoiceId,
                CustomField = info?.CustomField,
                MatchedOrderId = orderId,
                Matched = orderId.HasValue
            };
            responseDto.PayPalTransactions.Add(dto);
            if (orderId.HasValue)
            {
                matchedOrderIds.Add(orderId.Value);
                if (!matchedTransactionIdsByOrder.TryGetValue(orderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedTransactionIdsByOrder[orderId.Value] = list;
                }
                if (!string.IsNullOrWhiteSpace(dto.TransactionId))
                {
                    list.Add(dto.TransactionId!);
                }
                responseDto.Matches.Add(new ReconciliationMatchDto
                {
                    OrderId = orderId.Value,
                    TransactionId = dto.TransactionId ?? string.Empty,
                    EventCode = dto.EventCode,
                    Status = dto.Status,
                    Amount = dto.Amount,
                    Currency = dto.Currency
                });
            }
            else
            {
                responseDto.UnmatchedPayPalTransactions.Add(dto);
            }
        }

        var ordersToReport = orders
            .Where(o => (o.OrderDate >= fromUtc && o.OrderDate <= toUtc) || matchedOrderIds.Contains(o.Id))
            .OrderBy(o => o.OrderDate)
            .ToList();

        foreach (var order in ordersToReport)
        {
            paymentByOrder.TryGetValue(order.Id, out var payment);
            refundsByOrder.TryGetValue(order.Id, out var orderRefunds);
            orderRefunds ??= new List<RefundRecord>();
            var dto = new ReconciliationOrderDto
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = payment?.Currency ?? _payPal.Currency,
                Status = payment?.Status ?? order.PaymentStatus.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                RefundIds = orderRefunds.Where(r => !string.IsNullOrWhiteSpace(r.PayPalRefundId)).Select(r => r.PayPalRefundId!).ToList(),
                MatchedTransactionIds = matchedTransactionIdsByOrder.TryGetValue(order.Id, out var txIds) ? txIds : new List<string>(),
                Matched = matchedOrderIds.Contains(order.Id)
            };
            responseDto.EshopOrders.Add(dto);

            var hasPaymentActivity = payment is not null && payment.Status is "Authorized" or "Captured" or "PartiallyRefunded" or "Refunded";
            if (hasPaymentActivity && !dto.Matched)
            {
                responseDto.UnmatchedEshopOrders.Add(dto);
            }
        }

        responseDto.PayPalTransactionCount = responseDto.PayPalTransactions.Count;
        responseDto.EshopOrderCount = responseDto.EshopOrders.Count;
        if (transactions.Count == 0)
        {
            responseDto.Warning = noDataAvailable
                ? "PayPal had no transaction data available for the requested start date or range."
                : "PayPal returned no transactions for this range. Transaction reporting lags live activity, so recent payments may not appear yet.";
        }

        return responseDto;
    }

    private static bool IsStartDateUnavailable(PayPalException ex)
    {
        return ex.StatusCode == 404
            && ex.Message.Contains("start date", StringComparison.OrdinalIgnoreCase)
            && ex.Message.Contains("not available", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DateTimeOffset?> FindAvailableStartAsync(DateTimeOffset lower, DateTimeOffset upper, CancellationToken cancellationToken)
    {
        async Task<bool> CanQueryAsync(DateTimeOffset start)
        {
            var end = start.AddDays(1);
            if (end > upper)
            {
                end = upper;
            }
            if (end <= start)
            {
                end = start.AddSeconds(1);
            }
            try
            {
                await _payPal.SearchTransactionsAsync(FormatQueryDate(start), FormatQueryDate(end), 1, 1, cancellationToken);
                return true;
            }
            catch (PayPalException ex) when (IsStartDateUnavailable(ex))
            {
                return false;
            }
        }

        if (upper <= lower)
        {
            return await CanQueryAsync(lower) ? lower : null;
        }
        if (!await CanQueryAsync(upper.AddSeconds(-1)))
        {
            return null;
        }
        var lo = lower;
        var hi = upper;
        while (hi - lo > TimeSpan.FromHours(1))
        {
            var mid = lo + TimeSpan.FromTicks((hi - lo).Ticks / 2);
            if (await CanQueryAsync(mid))
            {
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }
        return hi;
    }

    private async Task<EshopOrder?> GetOrderAsync(int orderId, string? buyerId, CancellationToken cancellationToken)
    {
        var query = _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .AsQueryable();
        if (buyerId is not null)
        {
            query = query.Where(o => o.BuyerId == buyerId);
        }
        return await query.FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<PaymentStateResponse> BuildPaymentStateAsync(EshopOrder order, PaymentRecord? payment, CancellationToken cancellationToken)
    {
        var refunds = await _db.Refunds.Where(r => r.OrderId == order.Id).OrderBy(r => r.CreatedAt).ToListAsync(cancellationToken);
        var refundable = payment is null ? 0m : Math.Max(0m, payment.CapturedAmount - payment.RefundedAmount);
        return new PaymentStateResponse
        {
            OrderId = order.Id,
            OrderStatus = order.PaymentStatus.ToString(),
            PaymentStatus = payment?.Status ?? order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            OrderTotal = order.Total(),
            Currency = payment?.Currency ?? _payPal.Currency,
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CaptureId is null ? null : payment.CapturedAmount,
            PayPalFee = payment?.FeeAmount,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m,
            RefundableAmount = refundable,
            Refunds = refunds.Select(r => new RefundDto
            {
                RefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }

    private async Task<AuthorizationWithAdditionalData?> ExtractAuthorizationFromOrderAsync(string paypalOrderId, CancellationToken cancellationToken)
    {
        var order = await _payPal.GetOrderAsync(paypalOrderId, cancellationToken);
        return ExtractAuthorization(order.PurchaseUnits);
    }

    private async Task<PaymentAuthorization?> TryGetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            return await _payPal.GetAuthorizedPaymentAsync(authorizationId, cancellationToken);
        }
        catch (PayPalException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task ReauthorizeAsync(EshopOrder order, PaymentRecord payment, CancellationToken cancellationToken)
    {
        if (payment.AuthorizationId is null)
        {
            throw new PayPalException($"Order {order.Id} has no authorization to renew.", 409);
        }

        try
        {
            var reauth = await _payPal.ReauthorizePaymentAsync(order.Id, payment.AuthorizationId, order.Total(), payment.Currency, payment.ProviderReference, cancellationToken);
            var newAuthId = string.IsNullOrWhiteSpace(reauth.Id) ? payment.AuthorizationId : reauth.Id!;
            payment.UpdateAuthorization(newAuthId, reauth.Status?.ToString() ?? "CREATED", ParseDate(reauth.ExpirationTime) ?? payment.AuthorizationExpiresAt);
            order.MarkPaymentAuthorized();
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Reauthorized order {OrderId}: authorization {AuthorizationId} status {Status}", order.Id, newAuthId, reauth.Status);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning(ex, "Reauthorize outcome unknown for order {OrderId}; checking authorization state", order.Id);
            var current = await TryGetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
            if (current is null || current.Status == AuthorizationStatus.Voided || current.Status == AuthorizationStatus.Denied)
            {
                throw new PayPalException($"Authorization {payment.AuthorizationId} for order {order.Id} can no longer be renewed. The operator must cancel order {order.Id} and have the shopper create and pay a new order.", 409, providerName: ex.ProviderName, providerDebugId: ex.ProviderDebugId, innerException: ex);
            }
            payment.UpdateAuthorization(current.Id ?? payment.AuthorizationId, current.Status?.ToString(), ParseDate(current.ExpirationTime) ?? payment.AuthorizationExpiresAt);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning(ex, "Could not reauthorize order {OrderId}", order.Id);
            throw new PayPalException($"Authorization {payment.AuthorizationId} for order {order.Id} can no longer be renewed ({ex.Message}). The operator must cancel order {order.Id} and have the shopper create and pay a new order.", 409, providerName: ex.ProviderName, providerDebugId: ex.ProviderDebugId, innerException: ex);
        }
    }

    private async Task<bool> TrySettleCaptureAsync(EshopOrder order, PaymentRecord payment, string claimId, CancellationToken cancellationToken)
    {
        if (payment.PayPalOrderId is null)
        {
            return false;
        }

        try
        {
            var paypalOrder = await _payPal.GetOrderAsync(payment.PayPalOrderId, cancellationToken);
            var capture = paypalOrder.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
            if (capture?.Id is null)
            {
                return false;
            }

            var capturedAmount = ParseMoney(capture.Amount?.Value) ?? order.Total();
            var fee = ParseMoney(capture.SellerReceivableBreakdown?.PaypalFee?.Value);
            var net = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value);
            payment.SetCapture(capture.Id, capture.Status?.ToString() ?? "COMPLETED", capturedAmount, fee, net);
            order.MarkCaptured();
            await CompleteClaimAsync(claimId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Settled unknown capture outcome for order {OrderId}: capture {CaptureId}", order.Id, capture.Id);
            return true;
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning(ex, "Could not settle capture outcome for order {OrderId}", order.Id);
            return false;
        }
    }

    private async Task<bool> TrySettleVoidAsync(PaymentRecord payment, CancellationToken cancellationToken)
    {
        if (payment.AuthorizationId is null)
        {
            return false;
        }
        try
        {
            var auth = await _payPal.GetAuthorizedPaymentAsync(payment.AuthorizationId, cancellationToken);
            if (auth.Status == AuthorizationStatus.Voided)
            {
                payment.SetAuthorizationStatus(auth.Status?.ToString() ?? "VOIDED");
                return true;
            }
            return false;
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning(ex, "Could not settle void outcome for authorization {AuthorizationId}", payment.AuthorizationId);
            return false;
        }
    }

    private async Task<PayPalServerSdk.Models.Refund?> TrySettleRefundAsync(PaymentRecord payment, string customId, CancellationToken cancellationToken)
    {
        if (payment.PayPalOrderId is null)
        {
            return null;
        }

        try
        {
            var paypalOrder = await _payPal.GetOrderAsync(payment.PayPalOrderId, cancellationToken);
            var refund = paypalOrder.PurchaseUnits?
                .SelectMany(u => u.Payments?.Refunds ?? Array.Empty<PayPalServerSdk.Models.Refund>())
                .FirstOrDefault(r => string.Equals(r.CustomId, customId, StringComparison.Ordinal));
            return refund?.Id is null ? null : refund;
        }
        catch (PayPalException ex)
        {
            _logger.LogWarning(ex, "Could not settle refund outcome for order {OrderId}", payment.OrderId);
            return null;
        }
    }

    private static PaymentSource BuildPaymentSource(CardRequest card) => new() { Card = card };

    private static CardRequest BuildCardRequest(CardDetailsRequest? nested, string? name, string? number, string? expiry, string? securityCode, string? cvv, PaymentAddressDto? billingAddress)
    {
        var cardName = nested?.Name ?? name;
        if (string.IsNullOrWhiteSpace(cardName))
        {
            cardName = "eShop Shopper";
        }

        var rawNumber = nested?.Number ?? number;
        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            throw new PayPalException("Card number is required.", 400);
        }
        var normalizedNumber = Regex.Replace(rawNumber, @"[\s-]", string.Empty);
        if (!Regex.IsMatch(normalizedNumber, @"^[0-9]{13,19}$"))
        {
            throw new PayPalException("Card number must contain 13 to 19 digits.", 400);
        }

        var normalizedExpiry = NormalizeExpiry(nested?.Expiry ?? expiry);
        var rawCode = nested?.SecurityCode ?? nested?.Cvv ?? securityCode ?? cvv;
        if (string.IsNullOrWhiteSpace(rawCode) || !Regex.IsMatch(rawCode.Trim(), @"^[0-9]{3,4}$"))
        {
            throw new PayPalException("Card security code must be 3 or 4 digits.", 400);
        }

        var addressDto = nested?.BillingAddress ?? billingAddress;
        if (addressDto is null)
        {
            addressDto = new PaymentAddressDto
            {
                AddressLine1 = "123 Main St.",
                AdminArea1 = "OH",
                AdminArea2 = "Kent",
                PostalCode = "44240",
                CountryCode = "US"
            };
        }
        var countryCode = (addressDto.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
        if (!Regex.IsMatch(countryCode, @"^[A-Z]{2}$"))
        {
            throw new PayPalException("Billing address countryCode must be a 2-letter ISO country code.", 400);
        }
        addressDto.CountryCode = countryCode;

        return new CardRequest
        {
            Name = cardName.Trim(),
            Number = normalizedNumber,
            Expiry = normalizedExpiry,
            SecurityCode = rawCode.Trim(),
            BillingAddress = PayPalService.ToPayPalAddress(addressDto)
        };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new PayPalException("Card expiry is required.", 400);
        }
        var value = expiry.Trim();
        if (Regex.IsMatch(value, @"^[0-9]{4}-(0[1-9]|1[0-2])$"))
        {
            return value;
        }
        var match = Regex.Match(value, @"^([0-9]{1,2})\s*[/\-]\s*([0-9]{2}|[0-9]{4})$");
        if (match.Success)
        {
            var month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var year = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (year < 100)
            {
                year += 2000;
            }
            if (month is < 1 or > 12)
            {
                throw new PayPalException("Card expiry month is invalid.", 400);
            }
            return $"{year:D4}-{month:D2}";
        }
        throw new PayPalException("Card expiry must be YYYY-MM or MM/YY.", 400);
    }

    private static bool HasCardInput(CardDetailsRequest? nested, string? name, string? number, string? expiry, string? securityCode, string? cvv, PaymentAddressDto? billingAddress)
    {
        return nested is not null
            || !string.IsNullOrWhiteSpace(name)
            || !string.IsNullOrWhiteSpace(number)
            || !string.IsNullOrWhiteSpace(expiry)
            || !string.IsNullOrWhiteSpace(securityCode)
            || !string.IsNullOrWhiteSpace(cvv)
            || billingAddress is not null;
    }

    private static string SanitizeCustomerId(string buyerId)
    {
        return "eshop-" + ShortHash(buyerId);
    }

    private static CardBrand? DetectCardBrand(string number)
    {
        if (string.IsNullOrEmpty(number))
        {
            return null;
        }
        if (number.StartsWith("4", StringComparison.Ordinal))
        {
            return CardBrand.Visa;
        }
        if (number.StartsWith("5", StringComparison.Ordinal) || number.StartsWith("2", StringComparison.Ordinal))
        {
            return CardBrand.Mastercard;
        }
        if (number.StartsWith("34", StringComparison.Ordinal) || number.StartsWith("37", StringComparison.Ordinal))
        {
            return CardBrand.Amex;
        }
        if (number.StartsWith("6", StringComparison.Ordinal))
        {
            return CardBrand.Discover;
        }
        return null;
    }

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static void AddId(Dictionary<string, int> map, string? id, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            map[id] = orderId;
        }
    }

    private static int? MatchOrderId(TransactionInformation? info, Dictionary<string, int> idToOrder, Dictionary<string, int> referenceToOrder, Dictionary<int, EshopOrder> orderById)
    {
        if (info is null)
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(info.TransactionId) && idToOrder.TryGetValue(info.TransactionId!, out var byTx))
        {
            return byTx;
        }
        if (!string.IsNullOrWhiteSpace(info.PaypalReferenceId) && idToOrder.TryGetValue(info.PaypalReferenceId!, out var byRef))
        {
            return byRef;
        }
        if (!string.IsNullOrWhiteSpace(info.InvoiceId) && referenceToOrder.TryGetValue(info.InvoiceId!, out var byInvoiceRef))
        {
            return byInvoiceRef;
        }
        if (!string.IsNullOrWhiteSpace(info.CustomField))
        {
            var custom = info.CustomField!.Trim();
            if (referenceToOrder.TryGetValue(custom, out var byCustomRef))
            {
                return byCustomRef;
            }
            foreach (var pair in referenceToOrder)
            {
                if (custom.StartsWith($"ESHOPR-{pair.Key}-", StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }
        return null;
    }

    private static string FormatQueryDate(DateTimeOffset date) => date.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static AuthorizationWithAdditionalData? ExtractAuthorization(IReadOnlyList<PurchaseUnit>? purchaseUnits)
    {
        return purchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
    }

    private static bool IsAuthorizationStale(PayPalException ex)
    {
        var text = $"{ex.ProviderName} {ex.Message}".ToLowerInvariant();
        return text.Contains("expired") || text.Contains("authorization_expired") || text.Contains("authorization_voided")
            || text.Contains("authorization is no longer valid") || text.Contains("reauthoriz") || text.Contains("honor");
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    private static decimal? ParseMoney(string? value)
    {
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static OrderItemDto MapOrderItem(EshopOrderItem item) => new()
    {
        CatalogItemId = item.ItemOrdered.CatalogItemId,
        ProductName = item.ItemOrdered.ProductName,
        UnitPrice = item.UnitPrice,
        Units = item.Units,
        LineTotal = item.UnitPrice * item.Units
    };

    private static OrderSummaryDto MapOrderSummary(EshopOrder order, PaymentRecord? payment, List<RefundRecord> refunds)
    {
        var refundable = payment is null ? 0m : Math.Max(0m, payment.CapturedAmount - payment.RefundedAmount);
        return new OrderSummaryDto
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = payment?.Currency ?? string.Empty,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = payment?.Status ?? order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CaptureId is null ? null : payment.CapturedAmount,
            PayPalFee = payment?.FeeAmount,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m,
            RefundableAmount = refundable,
            Refunds = refunds.Select(r => new RefundDto
            {
                RefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                CreatedAt = r.CreatedAt
            }).ToList(),
            Items = order.OrderItems.Select(MapOrderItem).ToList()
        };
    }

    private static RefundResponse BuildRefundResponse(EshopOrder order, PaymentRecord payment, RefundRecord refund)
    {
        return new RefundResponse
        {
            RefundId = refund.PayPalRefundId ?? string.Empty,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            TotalRefunded = payment.RefundedAmount,
            RefundableAmount = Math.Max(0m, payment.CapturedAmount - payment.RefundedAmount),
            OrderStatus = order.PaymentStatus.ToString()
        };
    }

    private async Task<bool> TryClaimAsync(string claimId, string operation, string reference, CancellationToken cancellationToken)
    {
        var claim = new PaymentOperationClaim(claimId, operation, reference);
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
        claim?.Complete();
    }

    private async Task ReleaseClaimAsync(string claimId, CancellationToken cancellationToken)
    {
        try
        {
            var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
            if (claim is not null)
            {
                _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release payment operation claim {ClaimId}", claimId);
        }
    }
}
