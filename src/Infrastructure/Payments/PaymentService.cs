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
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _db;
    private readonly PayPalClient _paypal;
    private readonly IOptionsMonitor<PayPalOptions> _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalClient paypal, IOptionsMonitor<PayPalOptions> options, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _options = options;
        _logger = logger;
    }

    public async Task<OrderView> CreateOrderAsync(string buyerId, IReadOnlyList<OrderItemRequest> items, ShippingAddressDetails? shippingAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }
        if (items is null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one order item is required.", "ORDER_ITEMS_REQUIRED");
        }
        if (items.Any(i => i.CatalogItemId <= 0 || i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "Every order item must have a positive catalogItemId and quantity.", "INVALID_ORDER_ITEM");
        }

        var catalogItemIds = items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _db.CatalogItems
            .Where(c => catalogItemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missingIds = catalogItemIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentOperationException(400, $"Catalog item(s) not found: {string.Join(", ", missingIds)}.", "CATALOG_ITEM_NOT_FOUND");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requested in items)
        {
            var catalogItem = catalogItems.First(c => c.Id == requested.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images\\products\\placeholder.png"
                : catalogItem.PictureUri;
            var productName = string.IsNullOrWhiteSpace(catalogItem.Name) ? $"Item {catalogItem.Id}" : catalogItem.Name;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, productName, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requested.Quantity));
        }

        var address = BuildShippingAddress(shippingAddress);
        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        var payment = new Payment(order.Id);
        order.AttachPayment(payment);
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);

        return MapOrder(order);
    }

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PaymentRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }
        if (request is null)
        {
            throw new PaymentOperationException(400, "A payment request body is required.", "PAYMENT_REQUEST_REQUIRED");
        }

        var hasSavedCard = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        var hasCard = request.Card is not null;
        if (hasSavedCard && hasCard)
        {
            throw new PaymentOperationException(400, "Specify either card details or paymentMethodId, not both.", "AMBIGUOUS_PAYMENT_SOURCE");
        }
        if (!hasSavedCard && !hasCard)
        {
            throw new PaymentOperationException(400, "Card details or a saved paymentMethodId are required.", "PAYMENT_SOURCE_REQUIRED");
        }

        var orderLock = GetOrderLock(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = order.Payment;
            if (payment is null)
            {
                throw new PaymentOperationException(500, "Order has no payment record.", "PAYMENT_RECORD_MISSING");
            }

            if (IsAuthorizedOrLater(payment.Status))
            {
                return MapOrder(order);
            }
            if (order.Status == OrderStatuses.Cancelled || payment.Status is PaymentStatuses.Voided or PaymentStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "Order is cancelled and cannot be paid.", "ORDER_CANCELLED");
            }

            PayPalPaymentSource paymentSource;
            string paymentMethodType;
            string? savedPaymentMethodId = null;

            if (hasSavedCard)
            {
                var saved = await _db.SavedPaymentMethods
                    .FirstOrDefaultAsync(s => s.Id == request.PaymentMethodId && s.OwnerId == buyerId, cancellationToken);
                if (saved is null)
                {
                    throw new PaymentOperationException(404, "Saved payment method not found.", "PAYMENT_METHOD_NOT_FOUND");
                }

                paymentSource = new PayPalPaymentSource
                {
                    Card = new PayPalCardRequest { VaultId = saved.PayPalVaultId }
                };
                paymentMethodType = "saved-card";
                savedPaymentMethodId = saved.Id;
            }
            else
            {
                var card = ValidateAndNormalizeCard(request.Card!);
                paymentSource = new PayPalPaymentSource
                {
                    Card = new PayPalCardRequest
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = card.BillingAddress
                    }
                };
                paymentMethodType = "card";
            }

            var currency = RequireCurrency();
            var amount = order.Total();
            if (amount <= 0)
            {
                throw new PaymentOperationException(400, "Order total must be greater than zero.", "INVALID_ORDER_TOTAL");
            }

            var amountValue = FormatMoney(amount);
            var token = Guid.NewGuid().ToString("N");
            var customId = $"eshop-order-{orderId}";
            var invoiceId = $"eshop-order-{orderId}-{token}";

            var purchaseUnit = new PayPalPurchaseUnitRequest
            {
                ReferenceId = "default",
                Amount = new PayPalAmountWithBreakdown
                {
                    CurrencyCode = currency,
                    Value = amountValue,
                    Breakdown = new PayPalAmountBreakdown
                    {
                        ItemTotal = new PayPalMoney { CurrencyCode = currency, Value = amountValue }
                    }
                },
                Description = Truncate($"eShop order {orderId}", 127),
                CustomId = customId,
                InvoiceId = invoiceId,
                Items = order.OrderItems.Select(item => new PayPalItemRequest
                {
                    Name = Truncate(string.IsNullOrWhiteSpace(item.ItemOrdered.ProductName) ? $"Item {item.ItemOrdered.CatalogItemId}" : item.ItemOrdered.ProductName, 127),
                    Quantity = item.Units.ToString(CultureInfo.InvariantCulture),
                    UnitAmount = new PayPalMoney { CurrencyCode = currency, Value = FormatMoney(item.UnitPrice) },
                    Category = "PHYSICAL_GOODS"
                }).ToList()
            };

            var orderRequest = new PayPalOrderRequest
            {
                Intent = "AUTHORIZE",
                PurchaseUnits = new List<PayPalPurchaseUnitRequest> { purchaseUnit },
                PaymentSource = paymentSource
            };

            PayPalOrderResponse orderResponse;
            try
            {
                orderResponse = await _paypal.CreateOrderAsync(orderRequest, $"eshop-pay-{token}", cancellationToken);
                ThrowIfBrowserActionRequired(orderResponse.Status);

                var authorization = GetFirstAuthorization(orderResponse);
                if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
                {
                    if (string.Equals(orderResponse.Status, "CREATED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(orderResponse.Status, "APPROVED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(orderResponse.Status, "SAVED", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrWhiteSpace(orderResponse.Id))
                        {
                            throw new PaymentOperationException(502, "PayPal did not return an order id.", "PAYPAL_INVALID_RESPONSE");
                        }

                        var authorizeResponse = await _paypal.AuthorizeOrderAsync(
                            orderResponse.Id!,
                            new PayPalAuthorizeOrderRequest { PaymentSource = paymentSource },
                            $"eshop-auth-{token}",
                            cancellationToken);
                        ThrowIfBrowserActionRequired(authorizeResponse.Status);
                        authorization = GetFirstAuthorization(authorizeResponse);
                        orderResponse.Id ??= authorizeResponse.Id;
                    }
                }

                if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
                {
                    throw new PaymentOperationException(422, $"PayPal did not authorize the payment (order status: {orderResponse.Status ?? "unknown"}).", "AUTHORIZATION_FAILED");
                }
                if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentOperationException(422, $"PayPal did not authorize the payment (authorization status: {authorization.Status}).", "AUTHORIZATION_DECLINED");
                }
                if (string.IsNullOrWhiteSpace(orderResponse.Id))
                {
                    throw new PaymentOperationException(502, "PayPal did not return an order id.", "PAYPAL_INVALID_RESPONSE");
                }

                var authorizedAmount = ParseMoney(authorization.Amount) ?? amount;
                var authorizedCurrency = authorization.Amount?.CurrencyCode ?? currency;
                var expiresAt = ParseDate(authorization.ExpirationTime);

                payment.SetPayPalOrder(orderResponse.Id!, invoiceId, customId, paymentMethodType, savedPaymentMethodId);
                payment.SetAuthorized(authorization.Id!, authorization.Status ?? "CREATED", authorizedAmount, authorizedCurrency, expiresAt);
                order.MarkAuthorized();
                await _db.SaveChangesAsync(cancellationToken);

                return MapOrder(order);
            }
            catch (PayPalApiException ex)
            {
                if (IsBrowserActionRequired(ex))
                {
                    throw new PaymentOperationException(422, BrowserActionMessage, "PAYER_ACTION_REQUIRED");
                }
                throw new PaymentOperationException(TranslatePayPalStatus(ex), $"PayPal payment authorization failed: {BuildPayPalErrorText(ex)}", ex.Issue ?? ex.ErrorName);
            }
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = GetOrderLock(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = order.Payment;
            if (payment is null)
            {
                throw new PaymentOperationException(500, "Order has no payment record.", "PAYMENT_RECORD_MISSING");
            }

            if (IsCapturedOrRefunded(payment.Status) && !string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                return MapOrder(order);
            }
            if (order.Status == OrderStatuses.Cancelled || payment.Status is PaymentStatuses.Voided or PaymentStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "Order is cancelled and cannot be fulfilled.", "ORDER_CANCELLED");
            }
            if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new PaymentOperationException(409, "Order has not been authorized and cannot be fulfilled.", "ORDER_NOT_AUTHORIZED");
            }

            var currency = payment.AuthorizationCurrency ?? RequireCurrency();
            var amount = payment.AuthorizationAmount ?? order.Total();
            var authorizationId = payment.AuthorizationId!;
            var reauthorized = false;

            PayPalAuthorizationResponse? authorizationInfo = null;
            try
            {
                authorizationInfo = await _paypal.GetAuthorizationAsync(authorizationId, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning("Could not refresh PayPal authorization {AuthorizationId} before capture: {Message}", authorizationId, ex.Message);
            }

            if (authorizationInfo is not null)
            {
                var refreshedStatus = authorizationInfo.Status;
                var refreshedExpiry = ParseDate(authorizationInfo.ExpirationTime);
                if (!string.IsNullOrWhiteSpace(refreshedStatus))
                {
                    payment.UpdateAuthorizationStatus(refreshedStatus, refreshedExpiry);
                }

                if (string.Equals(refreshedStatus, "VOIDED", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(refreshedStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentOperationException(409, $"PayPal authorization {authorizationId} is {refreshedStatus} and cannot be captured. Cancel the order and collect a new payment authorization.", "AUTHORIZATION_NOT_CAPTURABLE");
                }
                if (string.Equals(refreshedStatus, "CAPTURED", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(refreshedStatus, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentOperationException(409, $"PayPal authorization {authorizationId} is already {refreshedStatus}.", "AUTHORIZATION_ALREADY_CAPTURED");
                }
            }

            var storedExpiry = payment.AuthorizationExpiresAt;
            var isStale = storedExpiry.HasValue && storedExpiry.Value <= DateTimeOffset.UtcNow.AddSeconds(60);
            if (isStale)
            {
                (authorizationId, amount, currency) = await ReauthorizeAsync(payment, order, authorizationId, amount, currency, cancellationToken);
                reauthorized = true;
            }

            PayPalCaptureResponse captureResponse;
            try
            {
                captureResponse = await CaptureAsync(authorizationId, amount, currency, orderId, cancellationToken);
            }
            catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex) && !reauthorized)
            {
                (authorizationId, amount, currency) = await ReauthorizeAsync(payment, order, authorizationId, amount, currency, cancellationToken);
                reauthorized = true;
                try
                {
                    captureResponse = await CaptureAsync(authorizationId, amount, currency, orderId, cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    throw new PaymentOperationException(TranslatePayPalStatus(retryEx), $"PayPal capture failed after reauthorization: {BuildPayPalErrorText(retryEx)}", retryEx.Issue ?? retryEx.ErrorName);
                }
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(TranslatePayPalStatus(ex), $"PayPal capture failed: {BuildPayPalErrorText(ex)}", ex.Issue ?? ex.ErrorName);
            }

            if (captureResponse is null || string.IsNullOrWhiteSpace(captureResponse.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a capture id.", "PAYPAL_INVALID_RESPONSE");
            }
            if (string.Equals(captureResponse.Status, "DECLINED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(captureResponse.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422, $"PayPal declined the capture (status: {captureResponse.Status}).", "CAPTURE_DECLINED");
            }

            var capturedAmount = ParseMoney(captureResponse.Amount)
                ?? ParseMoney(captureResponse.SellerReceivableBreakdown?.GrossAmount)
                ?? amount;
            var capturedCurrency = captureResponse.Amount?.CurrencyCode
                ?? captureResponse.SellerReceivableBreakdown?.GrossAmount?.CurrencyCode
                ?? currency;
            var fee = ParseMoney(captureResponse.SellerReceivableBreakdown?.PayPalFee);
            var net = ParseMoney(captureResponse.SellerReceivableBreakdown?.NetAmount)
                ?? (fee.HasValue ? capturedAmount - fee.Value : capturedAmount);

            payment.SetCaptured(
                captureResponse.Id!,
                captureResponse.Status ?? "COMPLETED",
                capturedAmount,
                capturedCurrency,
                fee,
                net);
            order.MarkFulfilled();
            await _db.SaveChangesAsync(cancellationToken);

            var view = MapOrder(order);
            view.Payment.Reauthorized = reauthorized;
            return view;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var orderLock = GetOrderLock(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = order.Payment;
            if (payment is null)
            {
                throw new PaymentOperationException(500, "Order has no payment record.", "PAYMENT_RECORD_MISSING");
            }

            if (order.Status == OrderStatuses.Cancelled || payment.Status is PaymentStatuses.Voided or PaymentStatuses.Cancelled)
            {
                return MapOrder(order);
            }
            if (!string.IsNullOrWhiteSpace(payment.CaptureId)
                || IsCapturedOrRefunded(payment.Status)
                || order.FulfillmentStatus == FulfillmentStatuses.Fulfilled)
            {
                throw new PaymentOperationException(409, "Order has already been fulfilled or captured and cannot be cancelled. Use the refunds endpoint instead.", "ORDER_ALREADY_FULFILLED");
            }

            if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                payment.SetCancelledWithoutPayment();
                order.MarkCancelledWithoutPayment();
                await _db.SaveChangesAsync(cancellationToken);
                return MapOrder(order);
            }

            var authorizationId = payment.AuthorizationId!;
            try
            {
                var response = await _paypal.VoidAuthorizationAsync(authorizationId, $"eshop-void-{authorizationId}", cancellationToken);
                payment.SetVoided(response?.Status ?? "VOIDED");
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex) || ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                payment.SetVoided("VOIDED");
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(TranslatePayPalStatus(ex), $"PayPal void failed: {BuildPayPalErrorText(ex)}", ex.Issue ?? ex.ErrorName);
            }

            order.MarkCancelled();
            await _db.SaveChangesAsync(cancellationToken);
            return MapOrder(order);
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<RefundOperationResult> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, string? note, bool allowAdminAccess = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "An idempotency key is required for refunds.", "IDEMPOTENCY_KEY_REQUIRED");
        }

        var orderLock = GetOrderLock(orderId);
        await orderLock.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || (!allowAdminAccess && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)))
            {
                throw new PaymentOperationException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = order.Payment;
            if (payment is null)
            {
                throw new PaymentOperationException(500, "Order has no payment record.", "PAYMENT_RECORD_MISSING");
            }

            var existing = payment.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return BuildRefundResult(existing, order, payment, replayed: true);
            }

            if (string.IsNullOrWhiteSpace(payment.CaptureId) || !IsCapturedOrRefunded(payment.Status))
            {
                throw new PaymentOperationException(409, "Only a captured (fulfilled) payment can be refunded.", "PAYMENT_NOT_CAPTURED");
            }

            var capturedAmount = payment.CapturedAmount ?? 0m;
            if (capturedAmount <= 0m)
            {
                throw new PaymentOperationException(409, "The captured amount is not available for refund.", "PAYMENT_NOT_CAPTURED");
            }

            var alreadyRefunded = payment.Refunds
                .Where(r => !IsFailedRefundStatus(r.Status))
                .Sum(r => r.Amount);
            var remaining = Math.Round(capturedAmount - alreadyRefunded, 2, MidpointRounding.AwayFromZero);
            if (remaining <= 0m)
            {
                throw new PaymentOperationException(422, "The captured payment has already been fully refunded; no refundable amount remains.", "REFUND_EXCEEDS_CAPTURE");
            }

            var currency = payment.CapturedCurrency ?? RequireCurrency();
            var requestedAmount = amount.HasValue
                ? Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero)
                : remaining;

            if (requestedAmount <= 0m)
            {
                throw new PaymentOperationException(400, "Refund amount must be greater than zero.", "INVALID_REFUND_AMOUNT");
            }
            if (requestedAmount > remaining + 0.0001m)
            {
                throw new PaymentOperationException(
                    422,
                    $"Refund amount {FormatMoney(requestedAmount)} {currency} exceeds the remaining refundable amount of {FormatMoney(remaining)} {currency}.",
                    "REFUND_EXCEEDS_CAPTURE");
            }

            var invoiceId = $"eshop-order-{orderId}-ref-{Guid.NewGuid():N}";
            var customId = SanitizeCustomId(idempotencyKey);
            var requestId = BuildRefundRequestId(payment.CaptureId!, idempotencyKey);

            var refundRequest = new PayPalRefundRequest
            {
                Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatMoney(requestedAmount) },
                CustomId = customId,
                InvoiceId = invoiceId,
                NoteToPayer = string.IsNullOrWhiteSpace(note) ? null : Truncate(note, 1000)
            };

            PayPalRefundResponse refundResponse;
            try
            {
                refundResponse = await _paypal.RefundCaptureAsync(payment.CaptureId!, refundRequest, requestId, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(TranslatePayPalStatus(ex), $"PayPal refund failed: {BuildPayPalErrorText(ex)}", ex.Issue ?? ex.ErrorName);
            }

            if (refundResponse is null || string.IsNullOrWhiteSpace(refundResponse.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a refund id.", "PAYPAL_INVALID_RESPONSE");
            }

            var refundedAmount = ParseMoney(refundResponse.Amount) ?? requestedAmount;
            var refundCurrency = refundResponse.Amount?.CurrencyCode ?? currency;
            var refundStatus = refundResponse.Status ?? "COMPLETED";
            var fee = ParseMoney(refundResponse.SellerPayableBreakdown?.PayPalFee);
            var net = ParseMoney(refundResponse.SellerPayableBreakdown?.NetAmount);
            var totalRefunded = ParseMoney(refundResponse.SellerPayableBreakdown?.TotalRefundedAmount)
                ?? Math.Round(alreadyRefunded + refundedAmount, 2, MidpointRounding.AwayFromZero);

            var refund = new PaymentRefund(
                orderId,
                refundResponse.Id!,
                idempotencyKey,
                refundedAmount,
                refundCurrency,
                refundStatus,
                invoiceId,
                note,
                fee,
                net,
                totalRefunded);

            payment.Refunds.Add(refund);
            _db.PaymentRefunds.Add(refund);

            var newTotalRefunded = Math.Round(Math.Max(alreadyRefunded + refundedAmount, totalRefunded), 2, MidpointRounding.AwayFromZero);
            payment.SetRefundStatus(newTotalRefunded, capturedAmount);
            order.MarkRefunded(newTotalRefunded, capturedAmount);
            await _db.SaveChangesAsync(cancellationToken);

            return BuildRefundResult(refund, order, payment, replayed: false, newTotalRefunded, Math.Round(Math.Max(0m, capturedAmount - newTotalRefunded), 2, MidpointRounding.AwayFromZero));
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<IReadOnlyList<OrderView>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        return orders.Select(MapOrder).ToList();
    }

    public async Task<SavedPaymentMethodView> SavePaymentMethodAsync(string ownerId, CardDetails card, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }
        if (card is null)
        {
            throw new PaymentOperationException(400, "Card details are required.", "CARD_DETAILS_REQUIRED");
        }

        var normalized = ValidateAndNormalizeCard(card);
        var request = new PayPalPaymentTokenRequest
        {
            Customer = new PayPalCustomer { MerchantCustomerId = NormalizeCustomerId(ownerId) },
            PaymentSource = new PayPalVaultPaymentSource
            {
                Card = new PayPalCardRequest
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = normalized.BillingAddress
                }
            }
        };

        PayPalPaymentTokenResponse response;
        try
        {
            response = await _paypal.CreatePaymentTokenAsync(request, $"eshop-vault-{Guid.NewGuid():N}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            if (IsBrowserActionRequired(ex))
            {
                throw new PaymentOperationException(422, BrowserActionMessage, "PAYER_ACTION_REQUIRED");
            }
            throw new PaymentOperationException(TranslatePayPalStatus(ex), $"PayPal could not save the card: {BuildPayPalErrorText(ex)}", ex.Issue ?? ex.ErrorName);
        }

        if (response is null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a payment token id.", "PAYPAL_INVALID_RESPONSE");
        }
        if (string.Equals(response.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, BrowserActionMessage, "PAYER_ACTION_REQUIRED");
        }

        var cardResponse = response.PaymentSource?.Card;
        var last4 = cardResponse?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4))
        {
            last4 = normalized.Number.Length >= 4 ? normalized.Number[^4..] : normalized.Number;
        }

        var saved = new SavedPaymentMethod(
            Guid.NewGuid().ToString("N"),
            ownerId,
            response.Id!,
            response.Customer?.Id,
            cardResponse?.Name ?? normalized.Name,
            cardResponse?.Brand,
            last4,
            cardResponse?.Expiry ?? normalized.Expiry);

        _db.SavedPaymentMethods.Add(saved);
        await _db.SaveChangesAsync(cancellationToken);
        return MapSavedPaymentMethod(saved);
    }

    public async Task<IReadOnlyList<SavedPaymentMethodView>> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }

        var saved = await _db.SavedPaymentMethods
            .AsNoTracking()
            .Where(s => s.OwnerId == ownerId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken);

        return saved.Select(MapSavedPaymentMethod).ToList();
    }

    public async Task DeletePaymentMethodAsync(string ownerId, string paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }
        if (string.IsNullOrWhiteSpace(paymentMethodId))
        {
            throw new PaymentOperationException(400, "A paymentMethodId is required.", "PAYMENT_METHOD_ID_REQUIRED");
        }

        var saved = await _db.SavedPaymentMethods
            .FirstOrDefaultAsync(s => s.Id == paymentMethodId && s.OwnerId == ownerId, cancellationToken);
        if (saved is null)
        {
            throw new PaymentOperationException(404, "Saved payment method not found.", "PAYMENT_METHOD_NOT_FOUND");
        }

        try
        {
            await _paypal.DeletePaymentTokenAsync(saved.PayPalVaultId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Already removed at PayPal; remove the local record as well.
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(TranslatePayPalStatus(ex), $"PayPal could not delete the saved card: {BuildPayPalErrorText(ex)}", ex.Issue ?? ex.ErrorName);
        }

        _db.SavedPaymentMethods.Remove(saved);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        var fromUtc = TruncateToSecond(from.ToUniversalTime());
        var toUtc = TruncateToSecond(to.ToUniversalTime());
        if (toUtc < fromUtc)
        {
            throw new PaymentOperationException(400, "'to' must be on or after 'from'.", "INVALID_DATE_RANGE");
        }

        var transactionsById = new Dictionary<string, PayPalTransactionInfo>(StringComparer.OrdinalIgnoreCase);
        var cursor = fromUtc;
        while (cursor <= toUtc)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > toUtc)
            {
                chunkEnd = toUtc;
            }

            await FetchTransactionPagesAsync(cursor, chunkEnd, transactionsById, cancellationToken);

            if (chunkEnd >= toUtc)
            {
                break;
            }
            cursor = chunkEnd.AddSeconds(1);
        }

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .ToListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var identifierToOrderId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var order in orders)
        {
            AddIdentifier(identifierToOrderId, $"eshop-order-{order.Id}", order.Id);
            AddIdentifier(identifierToOrderId, order.Id.ToString(CultureInfo.InvariantCulture), order.Id);
            var payment = order.Payment;
            if (payment is null)
            {
                continue;
            }

            AddIdentifier(identifierToOrderId, payment.PayPalOrderId, order.Id);
            AddIdentifier(identifierToOrderId, payment.PayPalInvoiceId, order.Id);
            AddIdentifier(identifierToOrderId, payment.PayPalCustomId, order.Id);
            AddIdentifier(identifierToOrderId, payment.AuthorizationId, order.Id);
            AddIdentifier(identifierToOrderId, payment.CaptureId, order.Id);

            foreach (var refund in payment.Refunds)
            {
                AddIdentifier(identifierToOrderId, refund.PayPalRefundId, order.Id);
                AddIdentifier(identifierToOrderId, refund.PayPalInvoiceId, order.Id);
            }
        }

        var report = new ReconciliationReport
        {
            From = from,
            To = to
        };

        foreach (var info in transactionsById.Values)
        {
            var matchedOrderId = MatchOrderId(info, identifierToOrderId, ordersById);
            var transaction = new ReconciliationTransaction
            {
                TransactionId = info.TransactionId ?? string.Empty,
                PayPalReferenceId = info.PayPalReferenceId,
                PayPalReferenceIdType = info.PayPalReferenceIdType,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                Amount = ParseMoney(info.TransactionAmount),
                Currency = info.TransactionAmount?.CurrencyCode,
                Fee = ParseMoney(info.FeeAmount),
                InitiationDate = ParseDate(info.TransactionInitiationDate),
                InvoiceId = info.InvoiceId,
                CustomField = info.CustomField,
                Subject = info.TransactionSubject ?? info.TransactionNote,
                MatchedOrderId = matchedOrderId,
                MatchStatus = matchedOrderId.HasValue ? "matched" : "unmatched"
            };

            report.PayPalTransactions.Add(transaction);
            if (matchedOrderId.HasValue)
            {
                report.MatchedTransactions.Add(transaction);
            }
            else
            {
                report.UnmatchedPayPalTransactions.Add(transaction);
            }
        }

        report.Transactions = report.PayPalTransactions.ToList();
        report.TransactionCount = report.PayPalTransactions.Count;

        var inRangeOrders = orders
            .Where(o => o.OrderDate.ToUniversalTime() >= fromUtc && o.OrderDate.ToUniversalTime() <= toUtc)
            .OrderBy(o => o.OrderDate)
            .ToList();

        foreach (var order in inRangeOrders)
        {
            var matchedTransactions = report.PayPalTransactions
                .Where(t => t.MatchedOrderId == order.Id)
                .ToList();

            var payment = order.Payment;
            var currency = payment?.CapturedCurrency
                ?? payment?.AuthorizationCurrency
                ?? _options.CurrentValue.Currency
                ?? string.Empty;

            var reconciliationOrder = new ReconciliationOrder
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = currency,
                Status = order.Status,
                PaymentStatus = order.PaymentStatus,
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                MatchedTransactionIds = matchedTransactions.Select(t => t.TransactionId).ToList(),
                MatchStatus = matchedTransactions.Count > 0 ? "matched" : "unmatched"
            };

            report.EshopOrders.Add(reconciliationOrder);

            var hasMoneyMovement = payment is not null
                && (!string.IsNullOrWhiteSpace(payment.AuthorizationId)
                    || !string.IsNullOrWhiteSpace(payment.CaptureId)
                    || payment.Refunds.Count > 0);
            if (hasMoneyMovement && matchedTransactions.Count == 0)
            {
                report.UnmatchedEshopOrders.Add(reconciliationOrder);
            }
        }

        report.Summary = new ReconciliationSummary
        {
            PayPalTransactionCount = report.PayPalTransactions.Count,
            EshopOrderCount = report.EshopOrders.Count,
            MatchedCount = report.MatchedTransactions.Count,
            UnmatchedPayPalTransactionCount = report.UnmatchedPayPalTransactions.Count,
            UnmatchedEshopOrderCount = report.UnmatchedEshopOrders.Count
        };

        return report;
    }

    private async Task FetchTransactionPagesAsync(DateTimeOffset start, DateTimeOffset end, Dictionary<string, PayPalTransactionInfo> transactionsById, CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        var page = 1;
        var safety = 0;

        while (true)
        {
            var response = await _paypal.SearchTransactionsAsync(start, end, page, pageSize, cancellationToken);
            if (response is null)
            {
                break;
            }

            var details = response.TransactionDetails ?? new List<PayPalTransactionDetail>();
            foreach (var detail in details)
            {
                var info = detail.TransactionInfo;
                if (info is null)
                {
                    continue;
                }
                var key = !string.IsNullOrWhiteSpace(info.TransactionId)
                    ? info.TransactionId!
                    : $"{info.PayPalReferenceId}|{info.TransactionInitiationDate}|{info.TransactionEventCode}|{info.TransactionAmount?.Value}";
                transactionsById[key] = info;
            }

            var hasNext = false;
            if (response.TotalPages > 0)
            {
                hasNext = page < response.TotalPages;
            }
            else
            {
                var nextLink = response.Links?.FirstOrDefault(l => string.Equals(l.Rel, "next", StringComparison.OrdinalIgnoreCase));
                hasNext = !string.IsNullOrWhiteSpace(nextLink?.Href) || details.Count >= pageSize;
            }

            if (!hasNext)
            {
                break;
            }

            page++;
            safety++;
            if (safety > 10000)
            {
                throw new PaymentOperationException(502, "PayPal transaction search exceeded the maximum number of pages.", "RECONCILIATION_PAGINATION_LIMIT");
            }
        }
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<(string AuthorizationId, decimal Amount, string Currency)> ReauthorizeAsync(
        Payment payment,
        Order order,
        string oldAuthorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        var oldExpiry = payment.AuthorizationExpiresAt;
        try
        {
            var response = await _paypal.ReauthorizeAuthorizationAsync(
                oldAuthorizationId,
                new PayPalReauthorizeRequest
                {
                    Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatMoney(amount) }
                },
                BuildRequestId($"eshop-reauth-{oldAuthorizationId}-{Guid.NewGuid():N}"),
                cancellationToken);

            if (response is null || string.IsNullOrWhiteSpace(response.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a renewed authorization id.", "PAYPAL_INVALID_RESPONSE");
            }

            var newAmount = ParseMoney(response.Amount) ?? amount;
            var newCurrency = response.Amount?.CurrencyCode ?? currency;
            var newExpiry = ParseDate(response.ExpirationTime);
            payment.SetReauthorized(response.Id!, response.Status ?? "CREATED", newAmount, newCurrency, newExpiry);
            order.MarkAuthorized();
            await _db.SaveChangesAsync(cancellationToken);
            return (response.Id!, newAmount, newCurrency);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                422,
                BuildRenewalFailureMessage(order.Id, oldAuthorizationId, oldExpiry, ex),
                "AUTHORIZATION_NOT_RENEWABLE");
        }
    }

    private async Task<PayPalCaptureResponse> CaptureAsync(string authorizationId, decimal amount, string currency, int orderId, CancellationToken cancellationToken)
    {
        return await _paypal.CaptureAuthorizationAsync(
            authorizationId,
            new PayPalCaptureRequest
            {
                Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatMoney(amount) },
                FinalCapture = true
            },
            $"eshop-capture-{orderId}-{authorizationId}",
            cancellationToken);
    }

    private OrderView MapOrder(Order order)
    {
        var payment = order.Payment;
        var currency = payment?.CapturedCurrency
            ?? payment?.AuthorizationCurrency
            ?? _options.CurrentValue.Currency
            ?? string.Empty;

        var view = new OrderView
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Status = order.Status,
            PaymentStatus = order.PaymentStatus,
            FulfillmentStatus = order.FulfillmentStatus,
            Total = order.Total(),
            Currency = currency,
            Items = order.OrderItems.Select(item => new OrderItemView
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                PictureUri = item.ItemOrdered.PictureUri,
                UnitPrice = item.UnitPrice,
                Units = item.Units,
                LineTotal = item.UnitPrice * item.Units
            }).ToList(),
            Payment = MapPayment(payment, order.Id)
        };

        return view;
    }

    private static PaymentView MapPayment(Payment? payment, int orderId)
    {
        if (payment is null)
        {
            return new PaymentView
            {
                OrderId = orderId,
                Status = PaymentStatuses.AwaitingPayment
            };
        }

        return new PaymentView
        {
            OrderId = payment.OrderId,
            Status = payment.Status,
            PayPalOrderId = payment.PayPalOrderId,
            PayPalInvoiceId = payment.PayPalInvoiceId,
            PayPalCustomId = payment.PayPalCustomId,
            PaymentMethodType = payment.PaymentMethodType,
            SavedPaymentMethodId = payment.SavedPaymentMethodId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationAmount = payment.AuthorizationAmount,
            AuthorizationCurrency = payment.AuthorizationCurrency,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAt = payment.AuthorizedAt,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            CapturedCurrency = payment.CapturedCurrency,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            CapturedAt = payment.CapturedAt,
            LastError = payment.LastError,
            CreatedAt = payment.CreatedAt,
            UpdatedAt = payment.UpdatedAt,
            Refunds = payment.Refunds
                .OrderBy(r => r.CreatedAt)
                .Select(MapRefund)
                .ToList()
        };
    }

    private static RefundView MapRefund(PaymentRefund refund)
    {
        return new RefundView
        {
            RefundId = refund.PayPalRefundId,
            PayPalRefundId = refund.PayPalRefundId,
            IdempotencyKey = refund.IdempotencyKey,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            Note = refund.Note,
            PayPalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount,
            TotalRefunded = refund.TotalRefunded,
            CreatedAt = refund.CreatedAt
        };
    }

    private static SavedPaymentMethodView MapSavedPaymentMethod(SavedPaymentMethod saved)
    {
        return new SavedPaymentMethodView
        {
            PaymentMethodId = saved.Id,
            CardholderName = saved.CardholderName,
            Brand = saved.Brand,
            Last4 = saved.Last4,
            Expiry = saved.Expiry,
            DisplayName = BuildDisplayName(saved.Brand, saved.Last4, saved.Expiry),
            CreatedAt = saved.CreatedAt
        };
    }

    private static string BuildDisplayName(string? brand, string? last4, string? expiry)
    {
        var brandPart = string.IsNullOrWhiteSpace(brand) ? "Card" : brand;
        var last4Part = string.IsNullOrWhiteSpace(last4) ? "****" : $"****{last4}";
        var expiryPart = string.IsNullOrWhiteSpace(expiry) ? string.Empty : $" exp {expiry}";
        return $"{brandPart} {last4Part}{expiryPart}";
    }

    private static RefundOperationResult BuildRefundResult(PaymentRefund refund, Order order, Payment payment, bool replayed, decimal? totalRefundedOverride = null, decimal? remainingOverride = null)
    {
        var captured = payment.CapturedAmount ?? 0m;
        var totalRefunded = totalRefundedOverride
            ?? refund.TotalRefunded
            ?? payment.Refunds.Where(r => !IsFailedRefundStatus(r.Status)).Sum(r => r.Amount);
        var remaining = remainingOverride ?? Math.Round(Math.Max(0m, captured - totalRefunded), 2, MidpointRounding.AwayFromZero);

        return new RefundOperationResult
        {
            Refund = MapRefund(refund),
            Order = MapOrderStatic(order, payment),
            Replayed = replayed,
            TotalRefunded = totalRefunded,
            RemainingRefundable = remaining
        };
    }

    private static OrderView MapOrderStatic(Order order, Payment? payment)
    {
        var currency = payment?.CapturedCurrency ?? payment?.AuthorizationCurrency ?? string.Empty;
        return new OrderView
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Status = order.Status,
            PaymentStatus = order.PaymentStatus,
            FulfillmentStatus = order.FulfillmentStatus,
            Total = order.Total(),
            Currency = currency,
            Items = order.OrderItems.Select(item => new OrderItemView
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                PictureUri = item.ItemOrdered.PictureUri,
                UnitPrice = item.UnitPrice,
                Units = item.Units,
                LineTotal = item.UnitPrice * item.Units
            }).ToList(),
            Payment = MapPayment(payment, order.Id)
        };
    }

    private static NormalizedCard ValidateAndNormalizeCard(CardDetails card)
    {
        if (string.IsNullOrWhiteSpace(card.Name))
        {
            throw new PaymentOperationException(400, "Cardholder name is required.", "INVALID_CARD");
        }

        var number = Regex.Replace(card.Number ?? string.Empty, @"[\s-]", string.Empty);
        if (!Regex.IsMatch(number, @"^[0-9]{13,19}$"))
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.", "INVALID_CARD");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (expiry is null)
        {
            throw new PaymentOperationException(400, "Card expiry must be a future or valid month in YYYY-MM format (for example 2028-04).", "INVALID_CARD");
        }

        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (!Regex.IsMatch(securityCode, @"^[0-9]{3,4}$"))
        {
            throw new PaymentOperationException(400, "Card security code must be 3 or 4 digits.", "INVALID_CARD");
        }

        PayPalBillingAddress? billingAddress = null;
        if (card.BillingAddress is not null)
        {
            var country = string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode) ? "US" : card.BillingAddress.CountryCode!.Trim().ToUpperInvariant();
            billingAddress = new PayPalBillingAddress
            {
                AddressLine1 = card.BillingAddress.AddressLine1,
                AddressLine2 = card.BillingAddress.AddressLine2,
                AdminArea1 = card.BillingAddress.AdminArea1,
                AdminArea2 = card.BillingAddress.AdminArea2,
                PostalCode = card.BillingAddress.PostalCode,
                CountryCode = country
            };
        }

        return new NormalizedCard
        {
            Name = card.Name.Trim(),
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = billingAddress
        };
    }

    private static string? NormalizeExpiry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        int year;
        int month;

        var ymd = Regex.Match(value, @"^(\d{4})-(\d{1,2})$");
        if (ymd.Success)
        {
            year = int.Parse(ymd.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(ymd.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            var slash = Regex.Match(value, @"^(\d{1,2})[/-](\d{2}|\d{4})$");
            if (!slash.Success)
            {
                return null;
            }
            month = int.Parse(slash.Groups[1].Value, CultureInfo.InvariantCulture);
            year = int.Parse(slash.Groups[2].Value, CultureInfo.InvariantCulture);
            if (slash.Groups[2].Value.Length == 2)
            {
                year += 2000;
            }
        }

        if (month < 1 || month > 12 || year < 2000 || year > 2099)
        {
            return null;
        }

        return $"{year:D4}-{month:D2}";
    }

    private static Address BuildShippingAddress(ShippingAddressDetails? details)
    {
        if (details is null)
        {
            return new Address("N/A", "N/A", string.Empty, "US", "00000");
        }

        return new Address(
            string.IsNullOrWhiteSpace(details.Street) ? "N/A" : details.Street!.Trim(),
            string.IsNullOrWhiteSpace(details.City) ? "N/A" : details.City!.Trim(),
            details.State?.Trim() ?? string.Empty,
            string.IsNullOrWhiteSpace(details.Country) ? "US" : details.Country!.Trim(),
            string.IsNullOrWhiteSpace(details.ZipCode) ? "00000" : details.ZipCode!.Trim());
    }

    private static string NormalizeCustomerId(string ownerId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ownerId))).ToLowerInvariant();
        return "eshop-" + hash[..32];
    }

    private static string BuildRequestId(string value)
    {
        return value.Length <= 108 ? value : value[..108];
    }

    private static string BuildRefundRequestId(string captureId, string idempotencyKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
        var value = $"eshop-refund-{captureId}-{hash}";
        return value.Length <= 108 ? value : value[..108];
    }

    private static string SanitizeCustomId(string idempotencyKey)
    {
        var sanitized = Regex.Replace(idempotencyKey, @"[^A-Za-z0-9\-_.,]", "_");
        if (sanitized.Length > 255)
        {
            sanitized = sanitized[..255];
        }
        return string.IsNullOrWhiteSpace(sanitized) ? "refund" : sanitized;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }
        return value[..maxLength];
    }

    private static PayPalAuthorizationResponse? GetFirstAuthorization(PayPalOrderResponse? response)
    {
        return response?.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
    }

    private void ThrowIfBrowserActionRequired(string? orderStatus)
    {
        if (string.Equals(orderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, BrowserActionMessage, "PAYER_ACTION_REQUIRED");
        }
    }

    private static bool IsBrowserActionRequired(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Issue} {ex.Description} {ex.Message}";
        return text.Contains("PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("3DS", StringComparison.OrdinalIgnoreCase)
            || text.Contains("THREE_D_SECURE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHENTICATION_REQUIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Issue} {ex.Description} {ex.Message}";
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("STALE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("REAUTHORIZE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("REAUTHORIZATION", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Issue} {ex.Description} {ex.Message}";
        return text.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase)
            || (text.Contains("VOIDED", StringComparison.OrdinalIgnoreCase) && ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity);
    }

    private static string BuildPayPalErrorText(PayPalApiException ex)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ex.Issue))
        {
            parts.Add(ex.Issue!);
        }
        if (!string.IsNullOrWhiteSpace(ex.Message))
        {
            parts.Add(ex.Message);
        }
        if (!string.IsNullOrWhiteSpace(ex.DebugId))
        {
            parts.Add($"debug_id={ex.DebugId}");
        }
        return string.Join(" - ", parts);
    }

    private static string BuildRenewalFailureMessage(int orderId, string oldAuthorizationId, DateTimeOffset? oldExpiry, PayPalApiException ex)
    {
        var expiryText = oldExpiry.HasValue ? $" (expired at {oldExpiry.Value:O})" : string.Empty;
        return $"PayPal authorization {oldAuthorizationId}{expiryText} is expired or stale and could not be reauthorized: {BuildPayPalErrorText(ex)}. "
            + $"The authorization can no longer be renewed. Cancel order {orderId} with POST /api/orders/{orderId}/cancel and have the shopper pay again to obtain a new payment authorization.";
    }

    private static int TranslatePayPalStatus(PayPalApiException ex)
    {
        var status = (int)ex.StatusCode;
        return status is 400 or 401 or 403 or 404 or 409 or 422 ? status : 502;
    }

    private static decimal? ParseMoney(PayPalMoney? money)
    {
        if (money is null || string.IsNullOrWhiteSpace(money.Value))
        {
            return null;
        }
        return decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string FormatMoney(decimal value)
    {
        return Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private string RequireCurrency()
    {
        var currency = _options.CurrentValue.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentOperationException(500, "PayPal:Currency is not configured.", "PAYPAL_CURRENCY_NOT_CONFIGURED");
        }
        return currency.Trim();
    }

    private static bool IsAuthorizedOrLater(string status)
    {
        return status is PaymentStatuses.Authorized
            or PaymentStatuses.Captured
            or PaymentStatuses.PartiallyRefunded
            or PaymentStatuses.Refunded;
    }

    private static bool IsCapturedOrRefunded(string status)
    {
        return status is PaymentStatuses.Captured
            or PaymentStatuses.PartiallyRefunded
            or PaymentStatuses.Refunded;
    }

    private static bool IsFailedRefundStatus(string status)
    {
        return status is "FAILED" or "CANCELLED" or "CANCELED";
    }

    private static SemaphoreSlim GetOrderLock(int orderId)
    {
        return OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
    }

    private static void AddIdentifier(Dictionary<string, int> map, string? identifier, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(identifier))
        {
            map[identifier!] = orderId;
        }
    }

    private static int? MatchOrderId(PayPalTransactionInfo info, Dictionary<string, int> identifierToOrderId, Dictionary<int, Order> ordersById)
    {
        var candidates = new[]
        {
            info.TransactionId,
            info.PayPalReferenceId,
            info.InvoiceId,
            info.CustomField
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }
            if (identifierToOrderId.TryGetValue(candidate!, out var orderId) && ordersById.ContainsKey(orderId))
            {
                return orderId;
            }
        }

        return null;
    }

    private static DateTimeOffset TruncateToSecond(DateTimeOffset value)
    {
        return new DateTimeOffset(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, TimeSpan.Zero);
    }

    private const string BrowserActionMessage = "PayPal requires the shopper to approve this payment in a browser (for example a 3D Secure challenge). Browser approval flows are not supported by this API.";

    private class NormalizedCard
    {
        public string Name { get; set; } = string.Empty;
        public string Number { get; set; } = string.Empty;
        public string Expiry { get; set; } = string.Empty;
        public string SecurityCode { get; set; } = string.Empty;
        public PayPalBillingAddress? BillingAddress { get; set; }
    }
}


