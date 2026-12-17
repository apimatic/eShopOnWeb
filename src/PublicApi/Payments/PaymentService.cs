using System;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalAddress = PayPalServerSdk.Models.Address;
using PayPalCardRequest = PayPalServerSdk.Models.CardRequest;
using PayPalOrder = PayPalServerSdk.Models.Order;
using CheckoutPaymentIntent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent;
using PaymentInitiator = PayPalServerSdk.Models.Enums.PaymentInitiator;
using StoredPaymentSourcePaymentType = PayPalServerSdk.Models.Enums.StoredPaymentSourcePaymentType;
using StoredPaymentSourceUsageType = PayPalServerSdk.Models.Enums.StoredPaymentSourceUsageType;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using EshopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using EshopPaymentMethod = Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate.PaymentMethod;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentService
{
    private const int MaxTransactionPageSize = 500;
    private const int MaxTransactionPagesPerWindow = 1000;
    private const int MaxReconciliationWindows = 500;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly PayPalSettings _settings;
    private readonly PaymentOperationCoordinator _coordinator;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext db,
        PayPalGateway gateway,
        IOptions<PayPalSettings> settings,
        PaymentOperationCoordinator coordinator,
        IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _gateway = gateway;
        _settings = settings.Value;
        _coordinator = coordinator;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    private string Currency => _settings.Currency.Trim().ToUpperInvariant();

    public async Task<CreateOrderResponse> CreateOrderAsync(
        string buyerId,
        CreateOrderRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw PaymentOperationException.BadRequest("An authenticated shopper identity is required.");
        }
        var requestedItems = request.Items ?? new List<OrderItemRequestDto>();
        if (requestedItems.Count == 0 && request.CatalogItemId.HasValue && request.Quantity.HasValue && request.Quantity.Value > 0)
        {
            requestedItems.Add(new OrderItemRequestDto
            {
                CatalogItemId = request.CatalogItemId.Value,
                Quantity = request.Quantity.Value
            });
        }
        if (requestedItems.Count == 0)
        {
            throw PaymentOperationException.BadRequest("At least one catalog item is required.");
        }

        var quantities = new Dictionary<int, int>();
        foreach (var item in requestedItems)
        {
            var catalogItemId = item.CatalogItemId > 0 ? item.CatalogItemId : (item.Id ?? item.ProductId ?? 0);
            if (catalogItemId <= 0 || item.Quantity <= 0)
            {
                throw PaymentOperationException.BadRequest("Each item requires a positive catalogItemId and quantity.");
            }
            quantities[catalogItemId] = quantities.TryGetValue(catalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var catalogIds = quantities.Keys.ToList();
        var catalogItems = await _db.CatalogItems
            .Where(item => catalogIds.Contains(item.Id))
            .ToListAsync(ct);

        if (catalogItems.Count != catalogIds.Count)
        {
            var missing = catalogIds.Except(catalogItems.Select(i => i.Id)).ToList();
            throw PaymentOperationException.BadRequest(
                $"Unknown catalog item id(s): {string.Join(", ", missing)}.",
                "CATALOG_ITEM_NOT_FOUND");
        }

        var orderItems = new List<OrderItem>();
        foreach (var catalogItem in catalogItems)
        {
            var ordered = new CatalogItemOrdered(
                catalogItem.Id,
                catalogItem.Name,
                _uriComposer.ComposePicUri(catalogItem.PictureUri));
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, quantities[catalogItem.Id]));
        }

        var shippingAddress = MapOrderAddress(request.ShippingAddress);
        var order = new EshopOrder(buyerId, shippingAddress, orderItems, Currency);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Created eShop order {OrderId} for buyer {BuyerId} with total {Total} {Currency}.",
            order.Id,
            buyerId,
            order.Total(),
            order.Currency);

        return new CreateOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = order.Currency ?? Currency,
            OrderDate = order.OrderDate
        };
    }

    public async Task<PayOrderResponse> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderRequest request,
        CancellationToken ct)
    {
        using var orderLock = await _coordinator.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderForBuyerAsync(orderId, buyerId, ct);
        if (order is null)
        {
            throw PaymentOperationException.NotFound("Order not found.");
        }

        if (order.Status == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Voided)
        {
            throw PaymentOperationException.Conflict("A cancelled order cannot be paid.", "ORDER_CANCELLED");
        }

        if (order.PaymentStatus is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return BuildPayResponse(order);
        }

        if (order.PaymentStatus != PaymentStatus.AwaitingPayment)
        {
            throw PaymentOperationException.Conflict("The order is not awaiting payment.", "ORDER_NOT_PAYABLE");
        }

        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0m)
        {
            throw PaymentOperationException.BadRequest("The order total must be greater than zero.");
        }

        var savedCardId = request.PaymentMethodId ?? request.SavedCardId ?? request.SavedPaymentMethodId;
        EshopPaymentMethod? savedCard = null;
        PayPalCardRequest cardRequest;
        if (savedCardId.HasValue)
        {
            savedCard = await _db.PaymentMethods
                .FirstOrDefaultAsync(pm => pm.Id == savedCardId.Value && pm.OwnerId == buyerId, ct);
            if (savedCard is null || string.IsNullOrWhiteSpace(savedCard.CardId))
            {
                throw PaymentOperationException.NotFound("Saved card not found.", "PAYMENT_METHOD_NOT_FOUND");
            }

            cardRequest = new PayPalCardRequest
            {
                VaultId = savedCard.CardId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.OneTime,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            };
        }
        else
        {
            var card = ResolveCard(request.Card ?? new CardDetailsRequest(), FirstNonEmpty(request.Number, request.CardNumber), FirstNonEmpty(request.Expiry, request.CardExpiry), FirstNonEmpty(request.SecurityCode, request.CardSecurityCode), request.Cvv, request.Cvc, FirstNonEmpty(request.Name, request.CardholderName), request.BillingAddress, order.ShipToAddress);
            cardRequest = new PayPalCardRequest
            {
                Name = card.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = card.BillingAddress
            };
        }

        var claimKey = $"pay:{orderId}";
        if (!await TryClaimAsync(claimKey, "pay", orderId, ct))
        {
            await _db.Entry(order).ReloadAsync(ct);
            if (order.PaymentStatus is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return BuildPayResponse(order);
            }
            throw PaymentOperationException.Conflict("A payment for this order is already in progress.", "PAYMENT_IN_PROGRESS");
        }

        if (string.IsNullOrWhiteSpace(order.Currency))
        {
            order.SetCurrency(Currency);
        }

        var orderRequest = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PurchaseUnits =
            [
                new PurchaseUnitRequest
                {
                    Amount = new AmountWithBreakdown
                    {
                        CurrencyCode = order.Currency ?? Currency,
                        Value = FormatAmount(total)
                    },
                    CustomId = BuildOrderCustomId(order),
                    InvoiceId = BuildOrderInvoiceId(order),
                    Description = $"eShopOnWeb order {order.Id}"
                }
            ],
            PaymentSource = new PaymentSource { Card = cardRequest }
        };

        try
        {
            PayPalOrder created;
            try
            {
                created = await _gateway.CreateOrderAsync(orderRequest, BuildRequestId($"ord{order.Id}-{OrderReference(order)}-create"), ct);
            }
            catch (PayPalProviderException ex) when (ex.IsUnknownOutcome)
            {
                _logger.LogWarning("CreateOrder outcome unknown for eShop order {OrderId}; retrying with the same PayPal request id.", order.Id);
                created = await _gateway.CreateOrderAsync(orderRequest, BuildRequestId($"ord{order.Id}-{OrderReference(order)}-create"), ct);
            }

            if (string.IsNullOrWhiteSpace(created.Id))
            {
                await ReleaseClaimAsync(claimKey, ct);
                throw PaymentOperationException.Unprocessable("PayPal did not return an order id.", "PAYPAL_ORDER_ID_MISSING");
            }

            order.SetPayPalOrderId(created.Id);
            await _db.SaveChangesAsync(ct);

            AuthorizationWithAdditionalData? authorization = FindAuthorization(created);
            if (authorization is null)
            {
                if (IsPayerActionRequired(created.Status?.Value))
                {
                    await ReleaseClaimAsync(claimKey, ct);
                    throw PayerActionRequiredException();
                }

                OrderAuthorizeResponse? authorized = null;
                try
                {
                    authorized = await _gateway.AuthorizeOrderAsync(created.Id, BuildRequestId($"ord{order.Id}-{OrderReference(order)}-auth"), ct);
                }
                catch (PayPalProviderException ex) when (ex.IsUnknownOutcome)
                {
                    var settled = await TrySettleAuthorizationFromPayPalAsync(order, created.Id, ct);
                    if (settled is not null)
                    {
                        return settled;
                    }
                    try
                    {
                        authorized = await _gateway.AuthorizeOrderAsync(created.Id, BuildRequestId($"ord{order.Id}-{OrderReference(order)}-auth"), ct);
                    }
                    catch (PayPalProviderException retryEx) when (retryEx.IsUnknownOutcome)
                    {
                        await ReleaseClaimAsync(claimKey, ct);
                        throw new PaymentOperationException(502, "PAYPAL_OUTCOME_UNKNOWN", "PayPal authorization outcome is unknown; retry payment.");
                    }
                    catch (PayPalProviderException retryEx)
                    {
                        await ReleaseClaimAsync(claimKey, ct);
                        throw MapProviderException(retryEx, "PayPal authorization failed");
                    }
                }
                catch (PayPalProviderException ex) when (ex.StatusCode == 422 && IsAlreadyAuthorized(ex.Message))
                {
                    // Direct-card order creation already authorized the payment; re-read the order below to settle it.
                }

                if (authorized is not null)
                {
                    authorization = FindAuthorization(authorized);
                    if (authorization is null && IsPayerActionRequired(authorized.Status?.Value))
                    {
                        await ReleaseClaimAsync(claimKey, ct);
                        throw PayerActionRequiredException();
                    }
                }

                if (authorization is null)
                {
                    var refreshed = await _gateway.GetOrderAsync(created.Id, ct);
                    if (IsPayerActionRequired(refreshed.Status?.Value))
                    {
                        await ReleaseClaimAsync(claimKey, ct);
                        throw PayerActionRequiredException();
                    }
                    authorization = FindAuthorization(refreshed);
                }
            }

            if (authorization is null)
            {
                await ReleaseClaimAsync(claimKey, ct);
                throw PaymentOperationException.Unprocessable(
                    "PayPal did not return an authorization for the order. The payment was not authorized.",
                    "PAYPAL_AUTHORIZATION_MISSING");
            }

            var authorizationId = authorization.Id;
            if (string.IsNullOrWhiteSpace(authorizationId))
            {
                await ReleaseClaimAsync(claimKey, ct);
                throw PaymentOperationException.Unprocessable("PayPal returned an authorization without an id.", "PAYPAL_AUTHORIZATION_MISSING");
            }

            order.MarkAuthorized(
                created.Id,
                authorizationId,
                authorization.Status?.Value ?? "CREATED",
                ParseDate(authorization.ExpirationTime),
                DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Authorized eShop order {OrderId}: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount} {Currency}.",
                order.Id,
                order.PayPalOrderId,
                order.PayPalAuthorizationId,
                total,
                order.Currency);

            return BuildPayResponse(order);
        }
        catch (PayPalProviderException ex)
        {
            await ReleaseClaimAsync(claimKey, ct);
            if (IsPayerActionRequired(ex.Message))
            {
                throw PayerActionRequiredException();
            }
            throw MapProviderException(ex, "PayPal payment failed");
        }
        catch (PaymentOperationException)
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
    }

    private async Task<PayOrderResponse?> TrySettleAuthorizationFromPayPalAsync(
        EshopOrder order,
        string paypalOrderId,
        CancellationToken ct)
    {
        try
        {
            var refreshed = await _gateway.GetOrderAsync(paypalOrderId, ct);
            if (IsPayerActionRequired(refreshed.Status?.Value))
            {
                throw PayerActionRequiredException();
            }
            var authorization = FindAuthorization(refreshed);
            if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                return null;
            }

            order.MarkAuthorized(
                paypalOrderId,
                authorization.Id,
                authorization.Status?.Value ?? "CREATED",
                ParseDate(authorization.ExpirationTime),
                DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(ct);
            return BuildPayResponse(order);
        }
        catch (PaymentOperationException)
        {
            throw;
        }
        catch (PayPalProviderException)
        {
            return null;
        }
    }

    public async Task<FulfilOrderResponse> FulfilOrderAsync(int orderId, CancellationToken ct)
    {
        using var orderLock = await _coordinator.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, ct);
        if (order is null)
        {
            throw PaymentOperationException.NotFound("Order not found.");
        }

        if (order.Status == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Voided)
        {
            throw PaymentOperationException.Conflict("A cancelled order cannot be fulfilled.", "ORDER_CANCELLED");
        }

        if (order.PaymentStatus == PaymentStatus.Captured && order.Status == OrderStatus.Fulfilled)
        {
            return BuildFulfilResponse(order, false);
        }

        if (order.PaymentStatus != PaymentStatus.Authorized)
        {
            throw PaymentOperationException.Conflict("Order must be authorized before it can be fulfilled.", "ORDER_NOT_AUTHORIZED");
        }

        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw PaymentOperationException.Conflict("Order has no PayPal authorization id.", "PAYPAL_AUTHORIZATION_MISSING");
        }

        var claimKey = $"capture:{orderId}";
        if (!await TryClaimAsync(claimKey, "capture", orderId, ct))
        {
            await _db.Entry(order).ReloadAsync(ct);
            if (order.PaymentStatus == PaymentStatus.Captured && order.Status == OrderStatus.Fulfilled)
            {
                return BuildFulfilResponse(order, false);
            }
            throw PaymentOperationException.Conflict("Fulfilment for this order is already in progress.", "CAPTURE_IN_PROGRESS");
        }

        var reauthorized = false;
        var authorizationId = order.PayPalAuthorizationId;
        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var currency = order.Currency ?? Currency;

        try
        {
            if (AuthorizationIsStale(order))
            {
                var renewed = await ReauthorizeAsync(order, authorizationId, total, currency, ct);
                authorizationId = renewed.AuthorizationId;
                reauthorized = true;
                await _db.SaveChangesAsync(ct);
            }

            CapturedPayment capture;
            try
            {
                capture = await CaptureAsync(order, authorizationId, total, currency, ct);
            }
            catch (PayPalProviderException ex) when (ex.IsAuthorizationExpired && !reauthorized)
            {
                _logger.LogWarning(
                    "Capture for eShop order {OrderId} reported an expired authorization {AuthorizationId}; reauthorizing.",
                    order.Id,
                    authorizationId);
                var renewed = await ReauthorizeAsync(order, authorizationId, total, currency, ct);
                authorizationId = renewed.AuthorizationId;
                reauthorized = true;
                await _db.SaveChangesAsync(ct);
                try
                {
                    capture = await CaptureAsync(order, authorizationId, total, currency, ct);
                }
                catch (PayPalProviderException retryEx) when (retryEx.IsUnknownOutcome)
                {
                    var settled = await TrySettleCaptureFromPayPalAsync(order, authorizationId, total, currency, ct);
                    if (settled is null)
                    {
                        await ReleaseClaimAsync(claimKey, ct);
                        throw new PaymentOperationException(502, "PAYPAL_OUTCOME_UNKNOWN", "PayPal capture outcome is unknown; retry fulfilment.");
                    }
                    return BuildFulfilResponse(order, reauthorized);
                }
            }
            catch (PayPalProviderException ex) when (ex.IsUnknownOutcome)
            {
                var settled = await TrySettleCaptureFromPayPalAsync(order, authorizationId, total, currency, ct);
                if (settled is null)
                {
                    await ReleaseClaimAsync(claimKey, ct);
                    throw new PaymentOperationException(502, "PAYPAL_OUTCOME_UNKNOWN", "PayPal capture outcome is unknown; retry fulfilment.");
                }
                return BuildFulfilResponse(order, reauthorized);
            }

            var status = capture.Status?.Value ?? "COMPLETED";
            if (string.Equals(status, "DECLINED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                await ReleaseClaimAsync(claimKey, ct);
                throw PaymentOperationException.Unprocessable($"PayPal capture was {status}.", "CAPTURE_FAILED");
            }

            if (string.IsNullOrWhiteSpace(capture.Id))
            {
                await ReleaseClaimAsync(claimKey, ct);
                throw PaymentOperationException.Unprocessable("PayPal did not return a capture id.", "PAYPAL_CAPTURE_ID_MISSING");
            }

            var capturedAmount = ParseMoney(capture.Amount?.Value) ?? ParseMoney(capture.SellerReceivableBreakdown?.GrossAmount?.Value) ?? total;
            var fee = ParseMoney(capture.SellerReceivableBreakdown?.PaypalFee?.Value);
            var net = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value);
            order.MarkCaptured(capture.Id, status, capturedAmount, fee, net, DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Captured eShop order {OrderId}: capture {CaptureId}, captured {CapturedAmount} {Currency}, fee {Fee}, net {Net}.",
                order.Id,
                capture.Id,
                capturedAmount,
                currency,
                fee,
                net);

            return BuildFulfilResponse(order, reauthorized);
        }
        catch (PayPalProviderException ex)
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw MapProviderException(ex, "PayPal fulfilment failed");
        }
        catch (PaymentOperationException)
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
    }

    private async Task<(string AuthorizationId, bool Reauthorized)> ReauthorizeAsync(
        EshopOrder order,
        string currentAuthorizationId,
        decimal amount,
        string currency,
        CancellationToken ct)
    {
        try
        {
            var response = await _gateway.ReauthorizePaymentAsync(
                currentAuthorizationId,
                new ReauthorizeRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = FormatAmount(amount) }
                },
                BuildRequestId($"ord{order.Id}-{OrderReference(order)}-reauth-{currentAuthorizationId}"),
                ct);

            var newId = string.IsNullOrWhiteSpace(response.Id) ? currentAuthorizationId : response.Id!;
            var status = response.Status?.Value ?? "CREATED";
            var expires = ParseDate(response.ExpirationTime);
            order.MarkAuthorizationRenewed(newId, status, expires);
            _logger.LogInformation(
                "Renewed PayPal authorization for eShop order {OrderId}: {AuthorizationId} ({Status}).",
                order.Id,
                newId,
                status);
            return (newId, true);
        }
        catch (PayPalProviderException ex) when (ex.IsUnknownOutcome)
        {
            var current = await _gateway.GetAuthorizedPaymentAsync(currentAuthorizationId, ct);
            var status = current.Status?.Value ?? "CREATED";
            var expires = ParseDate(current.ExpirationTime);
            order.MarkAuthorizationRenewed(current.Id ?? currentAuthorizationId, status, expires);
            if (IsAuthorizationUsable(status, expires))
            {
                return (current.Id ?? currentAuthorizationId, true);
            }
            throw new PaymentOperationException(
                409,
                "AUTHORIZATION_NOT_RENEWABLE",
                "The PayPal authorization has expired and its renewal outcome is unknown. Do not retry fulfilment; cancel the order or contact PayPal support with the order id.");
        }
        catch (PayPalProviderException ex)
        {
            if (ex.IsAuthorizationExpired || ex.StatusCode is 400 or 422 or 409 or 404)
            {
                throw new PaymentOperationException(
                    409,
                    "AUTHORIZATION_NOT_RENEWABLE",
                    "The PayPal authorization has expired and can no longer be renewed. The operator should cancel the order or arrange a new payment; retrying fulfilment will not succeed.",
                    ex);
            }
            throw;
        }
    }

    private Task<CapturedPayment> CaptureAsync(
        EshopOrder order,
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken ct) =>
        _gateway.CaptureAuthorizedPaymentAsync(
            authorizationId,
            new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatAmount(amount) },
                FinalCapture = true,
                InvoiceId = BuildOrderInvoiceId(order)
            },
            BuildRequestId($"ord{order.Id}-{OrderReference(order)}-cap-{authorizationId}"),
            ct);

    private async Task<FulfilOrderResponse?> TrySettleCaptureFromPayPalAsync(
        EshopOrder order,
        string authorizationId,
        decimal total,
        string currency,
        CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(order.PayPalOrderId))
            {
                var refreshed = await _gateway.GetOrderAsync(order.PayPalOrderId!, ct);
                var capture = FindCapture(refreshed);
                if (capture is not null && !string.IsNullOrWhiteSpace(capture.Id))
                {
                    var status = capture.Status?.Value ?? "COMPLETED";
                    var capturedAmount = ParseMoney(capture.Amount?.Value) ?? ParseMoney(capture.SellerReceivableBreakdown?.GrossAmount?.Value) ?? total;
                    order.MarkCaptured(
                        capture.Id,
                        status,
                        capturedAmount,
                        ParseMoney(capture.SellerReceivableBreakdown?.PaypalFee?.Value),
                        ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value),
                        DateTimeOffset.UtcNow);
                    await _db.SaveChangesAsync(ct);
                    return BuildFulfilResponse(order, false);
                }
            }

            var authorization = await _gateway.GetAuthorizedPaymentAsync(authorizationId, ct);
            if (string.Equals(authorization.Status?.Value, "CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                // Status says captured; re-read the order to obtain the capture id and breakdown.
                if (!string.IsNullOrWhiteSpace(order.PayPalOrderId))
                {
                    var refreshed = await _gateway.GetOrderAsync(order.PayPalOrderId!, ct);
                    var capture = FindCapture(refreshed);
                    if (capture is not null && !string.IsNullOrWhiteSpace(capture.Id))
                    {
                        order.MarkCaptured(
                            capture.Id,
                            capture.Status?.Value ?? "COMPLETED",
                            ParseMoney(capture.Amount?.Value) ?? total,
                            ParseMoney(capture.SellerReceivableBreakdown?.PaypalFee?.Value),
                            ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value),
                            DateTimeOffset.UtcNow);
                        await _db.SaveChangesAsync(ct);
                        return BuildFulfilResponse(order, false);
                    }
                }
            }
        }
        catch (PayPalProviderException)
        {
            return null;
        }
        return null;
    }

    public async Task<CancelOrderResponse> CancelOrderAsync(int orderId, CancellationToken ct)
    {
        using var orderLock = await _coordinator.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, ct);
        if (order is null)
        {
            throw PaymentOperationException.NotFound("Order not found.");
        }

        if (order.Status == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Voided)
        {
            return BuildCancelResponse(order);
        }

        if (order.Status == OrderStatus.Fulfilled ||
            order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            throw PaymentOperationException.Conflict(
                "An order that has already been fulfilled/captured cannot be cancelled. Use refunds instead.",
                "ORDER_ALREADY_FULFILLED");
        }

        if (order.PaymentStatus == PaymentStatus.AwaitingPayment)
        {
            order.MarkCancelled(null, DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Cancelled unpaid eShop order {OrderId}.", order.Id);
            return BuildCancelResponse(order);
        }

        if (order.PaymentStatus != PaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw PaymentOperationException.Conflict("The order cannot be cancelled in its current payment state.", "ORDER_NOT_CANCELLABLE");
        }

        var claimKey = $"void:{orderId}";
        if (!await TryClaimAsync(claimKey, "void", orderId, ct))
        {
            await _db.Entry(order).ReloadAsync(ct);
            if (order.PaymentStatus == PaymentStatus.Voided || order.Status == OrderStatus.Cancelled)
            {
                return BuildCancelResponse(order);
            }
            throw PaymentOperationException.Conflict("Cancellation for this order is already in progress.", "CANCEL_IN_PROGRESS");
        }

        try
        {
            var authorization = await _gateway.VoidPaymentAsync(
                order.PayPalAuthorizationId,
                BuildRequestId($"ord{order.Id}-{OrderReference(order)}-void-{order.PayPalAuthorizationId}"),
                ct);
            order.MarkCancelled(authorization.Status?.Value ?? "VOIDED", DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Voided PayPal authorization {AuthorizationId} for eShop order {OrderId}.",
                order.PayPalAuthorizationId,
                order.Id);
            return BuildCancelResponse(order);
        }
        catch (PayPalProviderException ex) when (ex.IsUnknownOutcome || ex.StatusCode is 409 or 422)
        {
            try
            {
                var current = await _gateway.GetAuthorizedPaymentAsync(order.PayPalAuthorizationId, ct);
                var status = current.Status?.Value ?? string.Empty;
                if (string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    order.MarkCancelled(status, DateTimeOffset.UtcNow);
                    await _db.SaveChangesAsync(ct);
                    return BuildCancelResponse(order);
                }
                if (string.Equals(status, "CAPTURED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                {
                    await ReleaseClaimAsync(claimKey, ct);
                    throw PaymentOperationException.Conflict("The order has already been captured and cannot be cancelled.", "ORDER_ALREADY_CAPTURED");
                }
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (PayPalProviderException)
            {
                // fall through to mapped error
            }

            await ReleaseClaimAsync(claimKey, ct);
            if (ex.IsUnknownOutcome)
            {
                throw new PaymentOperationException(502, "PAYPAL_OUTCOME_UNKNOWN", "PayPal cancellation outcome is unknown; retry cancellation.");
            }
            throw MapProviderException(ex, "PayPal cancellation failed");
        }
        catch (PayPalProviderException ex)
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw MapProviderException(ex, "PayPal cancellation failed");
        }
        catch (PaymentOperationException)
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
    }

    public async Task<RefundOrderResponse> RefundOrderAsync(
        string buyerId,
        int orderId,
        RefundOrderRequest request,
        string? headerIdempotencyKey,
        bool isAdmin,
        CancellationToken ct)
    {
        var idempotencyKey = (request.IdempotencyKey ?? headerIdempotencyKey)?.Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw PaymentOperationException.BadRequest(
                "An idempotencyKey is required for refunds (body.idempotencyKey or Idempotency-Key header).",
                "IDEMPOTENCY_KEY_REQUIRED");
        }
        if (idempotencyKey.Length > 200)
        {
            throw PaymentOperationException.BadRequest("idempotencyKey must be 200 characters or fewer.", "IDEMPOTENCY_KEY_TOO_LONG");
        }

        using var orderLock = await _coordinator.AcquireAsync($"order:{orderId}", ct);
        var order = isAdmin ? await LoadOrderAsync(orderId, ct) : await LoadOrderForBuyerAsync(orderId, buyerId, ct);
        if (order is null)
        {
            throw PaymentOperationException.NotFound("Order not found.");
        }

        if (order.PaymentStatus is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
        {
            throw PaymentOperationException.Conflict(
                "Only captured/fulfilled payments can be refunded.",
                "ORDER_NOT_CAPTURED");
        }
        if (string.IsNullOrWhiteSpace(order.PayPalCaptureId))
        {
            throw PaymentOperationException.Conflict("Order has no PayPal capture id to refund.", "PAYPAL_CAPTURE_MISSING");
        }

        var existing = await _db.PaymentRefunds
            .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
        {
            return await BuildRefundResponseAsync(order, existing, ct);
        }

        var claimKey = BuildRequestId($"refund:{orderId}:{idempotencyKey}");
        if (!await TryClaimAsync(claimKey, "refund", orderId, ct))
        {
            existing = await _db.PaymentRefunds
                .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, ct);
            if (existing is not null)
            {
                return await BuildRefundResponseAsync(order, existing, ct);
            }
            throw PaymentOperationException.Conflict(
                "A refund with this idempotency key is already in progress.",
                "REFUND_IN_PROGRESS");
        }

        try
        {
            var currency = order.Currency ?? Currency;
            var captured = order.CapturedAmount ?? decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
            var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
            var totalRefunded = ActiveRefundTotal(refunds);
            var remaining = decimal.Round(captured - totalRefunded, 2, MidpointRounding.AwayFromZero);
            if (remaining <= 0m)
            {
                await ReleaseClaimAsync(claimKey, ct);
                throw PaymentOperationException.Conflict("The order is already fully refunded.", "ORDER_FULLY_REFUNDED");
            }

            decimal requested;
            if (request.Amount.HasValue)
            {
                requested = decimal.Round(request.Amount.Value, 2, MidpointRounding.AwayFromZero);
                if (requested <= 0m)
                {
                    await ReleaseClaimAsync(claimKey, ct);
                    throw PaymentOperationException.BadRequest("Refund amount must be greater than zero.", "INVALID_REFUND_AMOUNT");
                }
                if (requested > remaining)
                {
                    await ReleaseClaimAsync(claimKey, ct);
                    throw PaymentOperationException.Conflict(
                        $"Refund amount {FormatAmount(requested)} exceeds the remaining refundable amount {FormatAmount(remaining)} {currency}.",
                        "REFUND_EXCEEDS_CAPTURED_AMOUNT");
                }
            }
            else
            {
                requested = remaining;
            }

            var customId = BuildRefundCustomId(order, idempotencyKey);
            var refundRequest = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatAmount(requested) },
                CustomId = customId,
                NoteToPayer = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason!.Trim()
            };

            Refund providerRefund;
            try
            {
                providerRefund = await _gateway.RefundCapturedPaymentAsync(
                    order.PayPalCaptureId,
                    refundRequest,
                    BuildRequestId($"ord{order.Id}-{OrderReference(order)}-refund-{idempotencyKey}"),
                    ct);
            }
            catch (PayPalProviderException ex) when (ex.IsUnknownOutcome)
            {
                var settled = await TrySettleRefundFromPayPalAsync(order, customId, requested, currency, idempotencyKey, request.Reason, ct);
                if (settled is not null)
                {
                    return await BuildRefundResponseAsync(order, settled, ct);
                }
                await ReleaseClaimAsync(claimKey, ct);
                throw new PaymentOperationException(
                    502,
                    "PAYPAL_OUTCOME_UNKNOWN",
                    "PayPal refund outcome is unknown; retry with the same idempotency key.");
            }

            var amount = ParseMoney(providerRefund.Amount?.Value) ?? requested;
            var status = providerRefund.Status?.Value ?? "PENDING";
            var refund = new PaymentRefund(
                orderId,
                providerRefund.Id,
                amount,
                currency,
                status,
                idempotencyKey,
                request.Reason);
            _db.PaymentRefunds.Add(refund);
            await _db.SaveChangesAsync(ct);

            var allRefunds = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
            order.MarkRefunded(ActiveRefundTotal(allRefunds));
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Refunded eShop order {OrderId}: refund {RefundId}, PayPal refund {PayPalRefundId}, amount {Amount} {Currency}, status {Status}.",
                orderId,
                refund.Id,
                refund.PayPalRefundId,
                refund.Amount,
                refund.Currency,
                refund.Status);

            return await BuildRefundResponseAsync(order, refund, ct);
        }
        catch (PayPalProviderException ex)
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw MapProviderException(ex, "PayPal refund failed");
        }
        catch (PaymentOperationException)
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(claimKey, ct);
            throw;
        }
    }

    private async Task<PaymentRefund?> TrySettleRefundFromPayPalAsync(
        EshopOrder order,
        string customId,
        decimal requestedAmount,
        string currency,
        string idempotencyKey,
        string? reason,
        CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
            {
                return null;
            }
            var refreshed = await _gateway.GetOrderAsync(order.PayPalOrderId, ct);
            var refunds = refreshed.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Refunds ?? Array.Empty<Refund>())
                .ToList() ?? new List<Refund>();
            var match = refunds.FirstOrDefault(r =>
                string.Equals(r.CustomId, customId, StringComparison.Ordinal) ||
                (ParseMoney(r.Amount?.Value) == requestedAmount &&
                 string.Equals(r.Amount?.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase)));
            if (match is null)
            {
                return null;
            }

            var refund = new PaymentRefund(
                order.Id,
                match.Id,
                ParseMoney(match.Amount?.Value) ?? requestedAmount,
                currency,
                match.Status?.Value ?? "PENDING",
                idempotencyKey,
                reason);
            _db.PaymentRefunds.Add(refund);
            await _db.SaveChangesAsync(ct);
            var allRefunds = await _db.PaymentRefunds.Where(r => r.OrderId == order.Id).ToListAsync(ct);
            order.MarkRefunded(ActiveRefundTotal(allRefunds));
            await _db.SaveChangesAsync(ct);
            return refund;
        }
        catch (PayPalProviderException)
        {
            return null;
        }
    }

    public async Task<CreatePaymentMethodResponse> SavePaymentMethodAsync(
        string ownerId,
        SavePaymentMethodRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw PaymentOperationException.BadRequest("An authenticated shopper identity is required.");
        }

        var card = ResolveCard(
            request.Card ?? new CardDetailsRequest(),
            FirstNonEmpty(request.Number, request.CardNumber),
            FirstNonEmpty(request.Expiry, request.CardExpiry),
            FirstNonEmpty(request.SecurityCode, request.CardSecurityCode),
            request.Cvv,
            request.Cvc,
            FirstNonEmpty(request.Name, request.CardholderName),
            request.BillingAddress,
            null);
        var customerKey = CustomerKey(ownerId);
        var body = new PaymentTokenRequest
        {
            Customer = new Customer { MerchantCustomerId = customerKey },
            PaymentSource = new PaymentTokenRequestPaymentSource
            {
                Card = new PaymentTokenRequestCard
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = card.BillingAddress
                }
            }
        };

        var requestId = BuildRequestId($"card-{Guid.NewGuid():N}");
        PaymentTokenResponse? token;
        try
        {
            token = await _gateway.CreatePaymentTokenAsync(body, requestId, ct);
        }
        catch (PayPalProviderException ex) when (ex.IsUnknownOutcome)
        {
            token = await TryFindCreatedTokenAsync(customerKey, card, ct);
            if (token is null)
            {
                throw new PaymentOperationException(
                    502,
                    "PAYPAL_OUTCOME_UNKNOWN",
                    "PayPal card vaulting outcome is unknown; retry saving the card.");
            }
        }
        catch (PayPalProviderException ex)
        {
            throw MapProviderException(ex, "PayPal could not save the card");
        }

        if (token is null || string.IsNullOrWhiteSpace(token.Id))
        {
            throw PaymentOperationException.Unprocessable("PayPal did not return a payment token id.", "PAYMENT_TOKEN_ID_MISSING");
        }

        var last4 = token.PaymentSource?.Card?.LastDigits ?? Last4(card.Number);
        var brand = token.PaymentSource?.Card?.Brand?.Value ?? "CARD";
        var expiry = token.PaymentSource?.Card?.Expiry ?? card.Expiry;
        var alias = $"{brand} ending {last4}";

        var entity = new EshopPaymentMethod(ownerId, token.Id!, last4, brand, expiry, alias);
        _db.PaymentMethods.Add(entity);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Saved PayPal card token {PaymentMethodId} for owner {OwnerId}: {Brand} ending {Last4}.",
            entity.Id,
            ownerId,
            brand,
            last4);

        return new CreatePaymentMethodResponse
        {
            PaymentMethodId = entity.Id,
            Brand = entity.Brand,
            Last4 = entity.Last4,
            Expiry = entity.Expiry,
            Alias = entity.Alias,
            CreatedAt = entity.CreatedAt
        };
    }

    private async Task<PaymentTokenResponse?> TryFindCreatedTokenAsync(
        string customerKey,
        ResolvedCard card,
        CancellationToken ct)
    {
        try
        {
            var last4 = Last4(card.Number);
            for (var page = 1; page <= 10; page++)
            {
                var response = await _gateway.ListCustomerPaymentTokensAsync(customerKey, page, 5, ct);
                var tokens = response.PaymentTokens;
                if (tokens is null || tokens.Count == 0)
                {
                    break;
                }
                foreach (var token in tokens)
                {
                    var tokenCard = token.PaymentSource?.Card;
                    if (string.Equals(tokenCard?.LastDigits, last4, StringComparison.Ordinal) &&
                        (string.IsNullOrWhiteSpace(tokenCard?.Expiry) ||
                         string.Equals(tokenCard?.Expiry, card.Expiry, StringComparison.Ordinal)))
                    {
                        return token;
                    }
                }
                if (response.TotalPages.HasValue && page >= response.TotalPages.Value)
                {
                    break;
                }
                if (!response.TotalPages.HasValue && tokens.Count < 5)
                {
                    break;
                }
            }
        }
        catch (PayPalProviderException)
        {
            return null;
        }
        return null;
    }

    public async Task<ListPaymentMethodsResponse> ListPaymentMethodsAsync(string ownerId, CancellationToken ct)
    {
        var cards = await _db.PaymentMethods
            .Where(pm => pm.OwnerId == ownerId)
            .OrderByDescending(pm => pm.CreatedAt)
            .ThenByDescending(pm => pm.Id)
            .ToListAsync(ct);

        return new ListPaymentMethodsResponse
        {
            PaymentMethods = cards.Select(ToPaymentMethodDto).ToList()
        };
    }

    public async Task<DeletePaymentMethodResponse> DeletePaymentMethodAsync(
        string ownerId,
        int paymentMethodId,
        CancellationToken ct)
    {
        var card = await _db.PaymentMethods
            .FirstOrDefaultAsync(pm => pm.Id == paymentMethodId && pm.OwnerId == ownerId, ct);
        if (card is null)
        {
            throw PaymentOperationException.NotFound("Saved card not found.", "PAYMENT_METHOD_NOT_FOUND");
        }
        if (string.IsNullOrWhiteSpace(card.CardId))
        {
            _db.PaymentMethods.Remove(card);
            await _db.SaveChangesAsync(ct);
            return new DeletePaymentMethodResponse { PaymentMethodId = paymentMethodId };
        }

        try
        {
            await _gateway.DeletePaymentTokenAsync(card.CardId, ct);
        }
        catch (PayPalProviderException ex) when (ex.IsUnknownOutcome)
        {
            var deleted = await IsTokenDeletedAsync(card.CardId, ct);
            if (!deleted)
            {
                throw new PaymentOperationException(502, "PAYPAL_OUTCOME_UNKNOWN", "PayPal card deletion outcome is unknown; retry deletion.");
            }
        }
        catch (PayPalProviderException ex) when (ex.StatusCode == 404)
        {
            // Already removed at PayPal; local removal is still the desired end state.
        }
        catch (PayPalProviderException ex)
        {
            throw MapProviderException(ex, "PayPal could not delete the saved card");
        }

        _db.PaymentMethods.Remove(card);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted saved card {PaymentMethodId} for owner {OwnerId}.", paymentMethodId, ownerId);
        return new DeletePaymentMethodResponse { PaymentMethodId = paymentMethodId };
    }

    private async Task<bool> IsTokenDeletedAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await _gateway.GetPaymentTokenAsync(tokenId, ct);
            return false;
        }
        catch (PayPalProviderException ex) when (ex.StatusCode == 404)
        {
            return true;
        }
        catch (PayPalProviderException)
        {
            return false;
        }
    }

    public async Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(ct);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = orderIds.Count == 0
            ? new List<PaymentRefund>()
            : await _db.PaymentRefunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(ct);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        return new MyOrdersResponse
        {
            Orders = orders.Select(order => BuildOrderSummary(order, refundsByOrder.TryGetValue(order.Id, out var list) ? list : new List<PaymentRefund>())).ToList()
        };
    }

    public async Task<ReconciliationResponse> ReconcileAsync(string? from, string? to, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw PaymentOperationException.BadRequest("from and to are required ISO-8601 date-times.", "INVALID_DATE_RANGE");
        }
        if (!TryParseIsoDate(from, out var fromDto) || !TryParseIsoDate(to, out var toDto))
        {
            throw PaymentOperationException.BadRequest("from and to must be ISO-8601 date-times.", "INVALID_DATE_RANGE");
        }
        var fromUtc = fromDto.ToUniversalTime();
        var toUtc = toDto.ToUniversalTime();
        if (toUtc < fromUtc)
        {
            throw PaymentOperationException.BadRequest("to must be on or after from.", "INVALID_DATE_RANGE");
        }

        var response = new ReconciliationResponse
        {
            From = FormatDate(fromUtc),
            To = FormatDate(toUtc),
            IsComplete = true
        };

        var windows = BuildDateWindows(fromUtc, toUtc, response.Warnings, out var windowsComplete);
        if (!windowsComplete)
        {
            response.IsComplete = false;
        }

        var transactions = new List<TransactionDetails>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var window in windows)
        {
            var windowResult = await FetchTransactionsForWindowAsync(window.Start, window.End, response.Warnings, ct);
            if (!windowResult.Complete)
            {
                response.IsComplete = false;
            }
            foreach (var transaction in windowResult.Transactions)
            {
                var key = TransactionKey(transaction);
                if (seen.Add(key))
                {
                    transactions.Add(transaction);
                }
            }
        }

        var candidateOrderIds = new HashSet<int>();
        var transactionIds = new HashSet<string>(StringComparer.Ordinal);
        var referenceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transaction in transactions)
        {
            var info = transaction.TransactionInfo;
            if (info is null)
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(info.TransactionId))
            {
                transactionIds.Add(info.TransactionId!);
            }
            if (!string.IsNullOrWhiteSpace(info.PaypalReferenceId))
            {
                referenceIds.Add(info.PaypalReferenceId!);
            }
            if (TryParseOrderIdFromReference(info.InvoiceId, out var invoiceOrderId) ||
                TryParseOrderIdFromReference(info.CustomField, out invoiceOrderId))
            {
                candidateOrderIds.Add(invoiceOrderId);
            }
        }

        var refundOrderIds = new List<int>();
        if (transactionIds.Count > 0)
        {
            refundOrderIds = await _db.PaymentRefunds
                .Where(r => r.PayPalRefundId != null && transactionIds.Contains(r.PayPalRefundId))
                .Select(r => r.OrderId)
                .Distinct()
                .ToListAsync(ct);
        }
        foreach (var id in refundOrderIds)
        {
            candidateOrderIds.Add(id);
        }

        var knownPayPalIds = transactionIds.Concat(referenceIds).ToList();
        var ordersQuery = _db.Orders.Include(o => o.OrderItems).ThenInclude(i => i.ItemOrdered).AsQueryable();
        var candidateList = candidateOrderIds.ToList();
        var orders = await ordersQuery
            .Where(o =>
                (o.OrderDate >= fromUtc && o.OrderDate <= toUtc) ||
                (candidateList.Count > 0 && candidateList.Contains(o.Id)) ||
                (knownPayPalIds.Count > 0 &&
                 ((o.PayPalOrderId != null && knownPayPalIds.Contains(o.PayPalOrderId)) ||
                  (o.PayPalAuthorizationId != null && knownPayPalIds.Contains(o.PayPalAuthorizationId)) ||
                  (o.PayPalCaptureId != null && knownPayPalIds.Contains(o.PayPalCaptureId)))))
            .ToListAsync(ct);

        var loadedOrderIds = orders.Select(o => o.Id).ToList();
        var refunds = loadedOrderIds.Count == 0
            ? new List<PaymentRefund>()
            : await _db.PaymentRefunds.Where(r => loadedOrderIds.Contains(r.OrderId)).ToListAsync(ct);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var referenceToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        var payPalIdToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            referenceToOrder[BuildOrderInvoiceId(order)] = order.Id;
            referenceToOrder[BuildOrderCustomId(order)] = order.Id;
            AddMapping(payPalIdToOrder, order.PayPalOrderId, order.Id);
            AddMapping(payPalIdToOrder, order.PayPalAuthorizationId, order.Id);
            AddMapping(payPalIdToOrder, order.PayPalCaptureId, order.Id);
            if (refundsByOrder.TryGetValue(order.Id, out var orderRefunds))
            {
                foreach (var refund in orderRefunds)
                {
                    referenceToOrder[BuildRefundCustomId(order, refund.IdempotencyKey)] = order.Id;
                    AddMapping(payPalIdToOrder, refund.PayPalRefundId, order.Id);
                }
            }
        }

        var transactionDtos = new List<PayPalTransactionDto>();
        var matchedByOrder = new Dictionary<int, List<string>>();
        foreach (var transaction in transactions)
        {
            var info = transaction.TransactionInfo;
            var dto = new PayPalTransactionDto
            {
                TransactionId = info?.TransactionId,
                PayPalReferenceId = info?.PaypalReferenceId,
                EventCode = info?.TransactionEventCode,
                Status = info?.TransactionStatus,
                InitiationDate = info?.TransactionInitiationDate,
                Amount = ParseMoney(info?.TransactionAmount?.Value),
                Currency = info?.TransactionAmount?.CurrencyCode,
                FeeAmount = ParseMoney(info?.FeeAmount?.Value),
                InvoiceId = info?.InvoiceId,
                CustomField = info?.CustomField,
                InstrumentType = info?.InstrumentType
            };

            int? matchedOrderId = null;
            if (!string.IsNullOrWhiteSpace(info?.InvoiceId) && referenceToOrder.TryGetValue(info!.InvoiceId!, out var byInvoiceId))
            {
                matchedOrderId = byInvoiceId;
            }
            else if (!string.IsNullOrWhiteSpace(info?.CustomField) && referenceToOrder.TryGetValue(info!.CustomField!, out var byCustomId))
            {
                matchedOrderId = byCustomId;
            }
            else if (!string.IsNullOrWhiteSpace(info?.TransactionId) && payPalIdToOrder.TryGetValue(info!.TransactionId!, out var byTransactionId))
            {
                matchedOrderId = byTransactionId;
            }
            else if (!string.IsNullOrWhiteSpace(info?.PaypalReferenceId) && payPalIdToOrder.TryGetValue(info!.PaypalReferenceId!, out var byReferenceId))
            {
                matchedOrderId = byReferenceId;
            }

            if (matchedOrderId.HasValue)
            {
                dto.Matched = true;
                dto.MatchedOrderId = matchedOrderId;
                if (!matchedByOrder.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedByOrder[matchedOrderId.Value] = list;
                }
                if (!string.IsNullOrWhiteSpace(dto.TransactionId) && !list.Contains(dto.TransactionId!))
                {
                    list.Add(dto.TransactionId!);
                }
            }

            transactionDtos.Add(dto);
        }

        var orderDtos = new List<ReconciliationOrderDto>();
        foreach (var order in orders.OrderBy(o => o.Id))
        {
            var orderRefunds = refundsByOrder.TryGetValue(order.Id, out var r) ? r : new List<PaymentRefund>();
            var matchedIds = matchedByOrder.TryGetValue(order.Id, out var ids) ? ids : new List<string>();
            orderDtos.Add(new ReconciliationOrderDto
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                PaymentStatus = order.PaymentStatus.ToString(),
                Total = order.Total(),
                Currency = order.Currency ?? Currency,
                OrderDate = order.OrderDate,
                PayPalOrderId = order.PayPalOrderId,
                PayPalAuthorizationId = order.PayPalAuthorizationId,
                PayPalCaptureId = order.PayPalCaptureId,
                RefundedAmount = ActiveRefundTotal(orderRefunds),
                MatchedTransactionIds = matchedIds,
                Matched = matchedIds.Count > 0
            });
        }

        response.PayPalTransactions = transactionDtos;
        response.EshopOrders = orderDtos;
        response.UnmatchedPayPalTransactions = transactionDtos.Where(t => !t.Matched).ToList();
        response.UnmatchedOrders = orderDtos
            .Where(o => !o.Matched &&
                        o.PaymentStatus is nameof(PaymentStatus.Authorized) or nameof(PaymentStatus.Captured) or nameof(PaymentStatus.PartiallyRefunded) or nameof(PaymentStatus.Refunded))
            .ToList();
        response.Summary = new ReconciliationSummaryDto
        {
            PayPalTransactionCount = transactionDtos.Count,
            EshopOrderCount = orderDtos.Count,
            MatchedTransactionCount = transactionDtos.Count(t => t.Matched),
            UnmatchedPayPalTransactionCount = response.UnmatchedPayPalTransactions.Count,
            MatchedOrderCount = orderDtos.Count(o => o.Matched),
            UnmatchedOrderCount = response.UnmatchedOrders.Count
        };

        return response;
    }

    private async Task<(List<TransactionDetails> Transactions, bool Complete)> FetchTransactionsForWindowAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        List<string> warnings,
        CancellationToken ct)
    {
        var complete = true;
        var result = new List<TransactionDetails>();
        var page = 1;
        var collected = 0;
        while (true)
        {
            SearchResponse pageResponse;
            try
            {
                pageResponse = await _gateway.SearchTransactionsAsync(
                    new SearchTransactionsRequest
                    {
                        StartDate = FormatDate(start),
                        EndDate = FormatDate(end),
                        Page = page,
                        PageSize = MaxTransactionPageSize,
                        Fields = "transaction_info",
                        BalanceAffectingRecordsOnly = "N"
                    },
                    ct);
            }
            catch (PayPalProviderException ex) when (ex.StatusCode == 404)
            {
                _logger.LogInformation(
                    "PayPal transaction reporting data was not available for {Start}..{End}; treating the window as empty.",
                    FormatDate(start),
                    FormatDate(end));
                return (result, true);
            }
            catch (PayPalProviderException ex)
            {
                throw MapProviderException(ex, "PayPal transaction search failed");
            }

            var details = pageResponse.TransactionDetails;
            if (details is not null)
            {
                result.AddRange(details);
                collected += details.Count;
            }

            if (pageResponse.TotalPages.HasValue)
            {
                if (page >= pageResponse.TotalPages.Value)
                {
                    break;
                }
            }
            else if (pageResponse.TotalItems.HasValue)
            {
                if (collected >= pageResponse.TotalItems.Value)
                {
                    break;
                }
            }
            else if (details is null || details.Count < MaxTransactionPageSize)
            {
                break;
            }

            if (page >= MaxTransactionPagesPerWindow)
            {
                complete = false;
                warnings.Add(
                    $"PayPal transaction search for {FormatDate(start)}..{FormatDate(end)} hit the {MaxTransactionPagesPerWindow}-page safety cap; results may be truncated.");
                break;
            }
            page++;
        }
        return (result, complete);
    }

    private static List<(DateTimeOffset Start, DateTimeOffset End)> BuildDateWindows(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        List<string> warnings,
        out bool complete)
    {
        complete = true;
        var windows = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        if (fromUtc == toUtc)
        {
            windows.Add((fromUtc, toUtc));
            return windows;
        }

        var cursor = fromUtc;
        while (cursor < toUtc)
        {
            if (windows.Count >= MaxReconciliationWindows)
            {
                complete = false;
                warnings.Add($"Date range split into more than {MaxReconciliationWindows} windows; later windows were not queried.");
                break;
            }
            var next = cursor.AddDays(30);
            if (next > toUtc)
            {
                next = toUtc;
            }
            windows.Add((cursor, next));
            cursor = next;
        }
        return windows;
    }

    private async Task<EshopOrder?> LoadOrderAsync(int orderId, CancellationToken ct) =>
        await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

    private async Task<EshopOrder?> LoadOrderForBuyerAsync(int orderId, string buyerId, CancellationToken ct) =>
        await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, ct);

    private async Task<bool> TryClaimAsync(string key, string operation, int? orderId, CancellationToken ct)
    {
        var existing = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing is not null)
        {
            return false;
        }
        var claim = new PaymentOperationClaim(key, operation, orderId);
        _db.PaymentOperationClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ReleaseClaimAsync(string key, CancellationToken ct)
    {
        try
        {
            var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
            if (claim is not null)
            {
                _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(ct);
            }
        }
        catch
        {
            // Best-effort release; the provider idempotency key still protects a retry.
        }
    }

    private static PaymentOperationException MapProviderException(PayPalProviderException ex, string prefix)
    {
        if (ex.IsUnknownOutcome)
        {
            return new PaymentOperationException(502, "PAYPAL_OUTCOME_UNKNOWN", $"{prefix}: PayPal outcome is unknown.", ex);
        }

        return ex.StatusCode switch
        {
            400 => new PaymentOperationException(400, string.IsNullOrWhiteSpace(ex.Code) ? "PAYPAL_BAD_REQUEST" : ex.Code, $"{prefix}: {ex.Message}", ex),
            401 or 403 => new PaymentOperationException(502, "PAYPAL_AUTH", "PayPal credentials were rejected.", ex),
            404 => new PaymentOperationException(404, string.IsNullOrWhiteSpace(ex.Code) ? "PAYPAL_NOT_FOUND" : ex.Code, $"{prefix}: {ex.Message}", ex),
            409 => new PaymentOperationException(409, string.IsNullOrWhiteSpace(ex.Code) ? "PAYPAL_CONFLICT" : ex.Code, $"{prefix}: {ex.Message}", ex),
            422 => new PaymentOperationException(422, string.IsNullOrWhiteSpace(ex.Code) ? "PAYPAL_UNPROCESSABLE" : ex.Code, $"{prefix}: {ex.Message}", ex),
            429 => new PaymentOperationException(503, "PAYPAL_RATE_LIMITED", "PayPal is rate limiting requests; try again shortly.", ex),
            _ => new PaymentOperationException(502, string.IsNullOrWhiteSpace(ex.Code) ? "PAYPAL_ERROR" : ex.Code, $"{prefix}: {ex.Message}", ex)
        };
    }

    private static PaymentOperationException PayerActionRequiredException() =>
        new(
            422,
            "PAYER_ACTION_REQUIRED",
            "PayPal requires the shopper to approve this card payment in a browser (3DS/payer action). Direct authorization could not complete.");

    private static bool IsAlreadyAuthorized(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains("ALREADY_AUTHORIZED", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("already authorized", StringComparison.OrdinalIgnoreCase));
    private static bool IsPayerActionRequired(string? value) =>
        string.Equals(value, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase);

    private static bool AuthorizationIsStale(EshopOrder order)
    {
        if (!order.AuthorizationExpiresAt.HasValue)
        {
            return false;
        }
        if (order.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow)
        {
            return true;
        }
        return string.Equals(order.PayPalAuthorizationStatus, "EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthorizationUsable(string status, DateTimeOffset? expiresAt)
    {
        if (string.Equals(status, "EXPIRED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return !expiresAt.HasValue || expiresAt.Value > DateTimeOffset.UtcNow;
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(OrderAuthorizeResponse response) =>
        response.PurchaseUnits?
            .SelectMany(pu => pu.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .FirstOrDefault();

    private static AuthorizationWithAdditionalData? FindAuthorization(PayPalOrder order) =>
        order.PurchaseUnits?
            .SelectMany(pu => pu.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .FirstOrDefault();

    private static OrdersCapture? FindCapture(PayPalOrder order) =>
        order.PurchaseUnits?
            .SelectMany(pu => pu.Payments?.Captures ?? Array.Empty<OrdersCapture>())
            .FirstOrDefault();

    private PayOrderResponse BuildPayResponse(EshopOrder order) => new()
    {
        OrderId = order.Id,
        Status = order.Status.ToString(),
        PaymentStatus = order.PaymentStatus.ToString(),
        PayPalOrderId = order.PayPalOrderId,
        PayPalAuthorizationId = order.PayPalAuthorizationId,
        AuthorizationStatus = order.PayPalAuthorizationStatus,
        AuthorizationExpiresAt = order.AuthorizationExpiresAt,
        Amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
        Currency = order.Currency ?? Currency
    };

    private FulfilOrderResponse BuildFulfilResponse(EshopOrder order, bool reauthorized) => new()
    {
        OrderId = order.Id,
        Status = order.Status.ToString(),
        PaymentStatus = order.PaymentStatus.ToString(),
        PayPalOrderId = order.PayPalOrderId,
        PayPalAuthorizationId = order.PayPalAuthorizationId,
        AuthorizationStatus = order.PayPalAuthorizationStatus,
        AuthorizationExpiresAt = order.AuthorizationExpiresAt,
        PayPalCaptureId = order.PayPalCaptureId,
        CaptureStatus = order.PayPalCaptureStatus,
        CapturedAmount = order.CapturedAmount ?? 0m,
        PayPalFee = order.PayPalFee,
        NetAmount = order.NetAmount,
        Currency = order.Currency ?? Currency,
        FulfilledAt = order.FulfilledAt,
        Reauthorized = reauthorized
    };

    private CancelOrderResponse BuildCancelResponse(EshopOrder order) => new()
    {
        OrderId = order.Id,
        Status = order.Status.ToString(),
        PaymentStatus = order.PaymentStatus.ToString(),
        PayPalAuthorizationId = order.PayPalAuthorizationId,
        AuthorizationStatus = order.PayPalAuthorizationStatus,
        CancelledAt = order.CancelledAt
    };

    private async Task<RefundOrderResponse> BuildRefundResponseAsync(EshopOrder order, PaymentRefund refund, CancellationToken ct)
    {
        var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == order.Id).ToListAsync(ct);
        var totalRefunded = ActiveRefundTotal(refunds);
        var captured = order.CapturedAmount ?? decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        return new RefundOrderResponse
        {
            RefundId = refund.Id,
            OrderId = order.Id,
            PayPalRefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            TotalRefunded = totalRefunded,
            RemainingRefundable = decimal.Round(Math.Max(0m, captured - totalRefunded), 2, MidpointRounding.AwayFromZero),
            PaymentStatus = order.PaymentStatus.ToString(),
            CreatedAt = refund.CreatedAt
        };
    }

    private static OrderSummaryDto BuildOrderSummary(EshopOrder order, List<PaymentRefund> refunds)
    {
        var captured = order.CapturedAmount ?? 0m;
        var refunded = ActiveRefundTotal(refunds);
        return new OrderSummaryDto
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = order.Currency ?? string.Empty,
            OrderDate = order.OrderDate,
            Items = order.OrderItems.Select(item => new OrderItemDto
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                UnitPrice = item.UnitPrice,
                Units = item.Units,
                LineTotal = item.UnitPrice * item.Units
            }).ToList(),
            Payment = new PaymentDetailsDto
            {
                PayPalOrderId = order.PayPalOrderId,
                PayPalAuthorizationId = order.PayPalAuthorizationId,
                AuthorizationStatus = order.PayPalAuthorizationStatus,
                AuthorizationExpiresAt = order.AuthorizationExpiresAt,
                AuthorizedAt = order.AuthorizedAt,
                PayPalCaptureId = order.PayPalCaptureId,
                CaptureStatus = order.PayPalCaptureStatus,
                CapturedAmount = order.CapturedAmount,
                PayPalFee = order.PayPalFee,
                NetAmount = order.NetAmount,
                RefundedAmount = refunded,
                RefundableAmount = decimal.Round(Math.Max(0m, captured - refunded), 2, MidpointRounding.AwayFromZero),
                FulfilledAt = order.FulfilledAt,
                CancelledAt = order.CancelledAt,
                Refunds = refunds.Select(ToRefundDto).ToList()
            }
        };
    }

    private static RefundDto ToRefundDto(PaymentRefund refund) => new()
    {
        RefundId = refund.Id,
        PayPalRefundId = refund.PayPalRefundId,
        Amount = refund.Amount,
        Currency = refund.Currency,
        Status = refund.Status,
        IdempotencyKey = refund.IdempotencyKey,
        Reason = refund.Reason,
        CreatedAt = refund.CreatedAt
    };

    private static PaymentMethodDto ToPaymentMethodDto(EshopPaymentMethod card) => new()
    {
        PaymentMethodId = card.Id,
        Brand = card.Brand,
        Last4 = card.Last4,
        Expiry = card.Expiry,
        Alias = card.Alias,
        CreatedAt = card.CreatedAt
    };

    private static decimal ActiveRefundTotal(IEnumerable<PaymentRefund> refunds) =>
        refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);

    private static ResolvedCard ResolveCard(
        CardDetailsRequest? nested,
        string? number,
        string? expiry,
        string? securityCode,
        string? cvv,
        string? cvc,
        string? name,
        AddressRequestDto? billingAddress,
        EshopAddress? fallbackAddress)
    {
        var source = nested ?? new CardDetailsRequest();
        var rawNumber = FirstNonEmpty(source.Number, source.CardNumber, number);
        var rawExpiry = FirstNonEmpty(source.Expiry, source.CardExpiry, expiry);
        var rawSecurity = FirstNonEmpty(source.SecurityCode, source.CardSecurityCode, source.Cvv, source.Cvc, securityCode, cvv, cvc);
        var rawName = FirstNonEmpty(source.Name, source.CardholderName, name);
        var billing = source.BillingAddress ?? billingAddress;

        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            throw PaymentOperationException.BadRequest("Card number is required.", "CARD_NUMBER_REQUIRED");
        }
        var normalizedNumber = Regex.Replace(rawNumber, @"[\s-]+", string.Empty);
        if (!Regex.IsMatch(normalizedNumber, "^[0-9]{13,19}$"))
        {
            throw PaymentOperationException.BadRequest("Card number must contain 13 to 19 digits.", "INVALID_CARD_NUMBER");
        }
        if (string.IsNullOrWhiteSpace(rawExpiry))
        {
            throw PaymentOperationException.BadRequest("Card expiry is required (YYYY-MM or MM/YY).", "CARD_EXPIRY_REQUIRED");
        }
        var normalizedExpiry = NormalizeExpiry(rawExpiry);
        if (string.IsNullOrWhiteSpace(rawSecurity) || !Regex.IsMatch(rawSecurity.Trim(), "^[0-9]{3,4}$"))
        {
            throw PaymentOperationException.BadRequest("Card security code must be 3 or 4 digits.", "INVALID_SECURITY_CODE");
        }
        var normalizedName = string.IsNullOrWhiteSpace(rawName) ? "eShop Customer" : rawName.Trim();
        var payPalAddress = MapPayPalAddress(billing, fallbackAddress);

        return new ResolvedCard(normalizedName, normalizedNumber, normalizedExpiry, rawSecurity.Trim(), payPalAddress);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        return string.Empty;
    }

    private static string NormalizeExpiry(string raw)
    {
        var value = raw.Trim();
        if (Regex.IsMatch(value, @"^\d{4}-(0[1-9]|1[0-2])$"))
        {
            return value;
        }
        if (Regex.IsMatch(value, @"^\d{4}/(0[1-9]|1[0-2])$"))
        {
            return value.Replace('/', '-');
        }
        if (Regex.IsMatch(value, @"^(0[1-9]|1[0-2])/\d{4}$"))
        {
            var parts = value.Split('/');
            return $"{parts[1]}-{parts[0]}";
        }
        if (Regex.IsMatch(value, @"^(0[1-9]|1[0-2])/\d{2}$"))
        {
            var parts = value.Split('/');
            return $"20{parts[1]}-{parts[0]}";
        }
        if (Regex.IsMatch(value, @"^(0[1-9]|1[0-2])-\d{4}$"))
        {
            var parts = value.Split('-');
            return $"{parts[1]}-{parts[0]}";
        }
        throw PaymentOperationException.BadRequest("Card expiry must use YYYY-MM or MM/YY format.", "INVALID_CARD_EXPIRY");
    }

    private static string Last4(string normalizedNumber) =>
        normalizedNumber.Length <= 4 ? normalizedNumber : normalizedNumber[^4..];

    private static PayPalAddress MapPayPalAddress(AddressRequestDto? address, EshopAddress? fallback)
    {
        if (address is not null &&
            (!string.IsNullOrWhiteSpace(address.Street) ||
             !string.IsNullOrWhiteSpace(address.City) ||
             !string.IsNullOrWhiteSpace(address.State) ||
             !string.IsNullOrWhiteSpace(address.Country) ||
             !string.IsNullOrWhiteSpace(address.ZipCode)))
        {
            var country = !string.IsNullOrWhiteSpace(address.Country) && address.Country!.Trim().Length == 2
                ? address.Country.Trim().ToUpperInvariant()
                : (fallback is not null && fallback.Country?.Trim().Length == 2 ? fallback.Country.Trim().ToUpperInvariant() : "US");
            return new PayPalAddress
            {
                CountryCode = country,
                AddressLine1 = NullIfWhite(address.Street),
                AdminArea2 = NullIfWhite(address.City),
                AdminArea1 = NullIfWhite(address.State),
                PostalCode = NullIfWhite(address.ZipCode)
            };
        }

        if (fallback is not null)
        {
            var fallbackCountry = !string.IsNullOrWhiteSpace(fallback.Country) && fallback.Country.Trim().Length == 2
                ? fallback.Country.Trim().ToUpperInvariant()
                : "US";
            return new PayPalAddress
            {
                CountryCode = fallbackCountry,
                AddressLine1 = NullIfWhite(fallback.Street),
                AdminArea2 = NullIfWhite(fallback.City),
                AdminArea1 = NullIfWhite(fallback.State),
                PostalCode = NullIfWhite(fallback.ZipCode)
            };
        }

        return new PayPalAddress { CountryCode = "US" };
    }

    private static EshopAddress MapOrderAddress(AddressRequestDto? address)
    {
        if (address is null)
        {
            return new EshopAddress("N/A", "N/A", "N/A", "US", "00000");
        }
        var country = !string.IsNullOrWhiteSpace(address.Country) && address.Country!.Trim().Length == 2
            ? address.Country.Trim().ToUpperInvariant()
            : "US";
        return new EshopAddress(
            string.IsNullOrWhiteSpace(address.Street) ? "N/A" : address.Street!.Trim(),
            string.IsNullOrWhiteSpace(address.City) ? "N/A" : address.City!.Trim(),
            string.IsNullOrWhiteSpace(address.State) ? "N/A" : address.State!.Trim(),
            country,
            string.IsNullOrWhiteSpace(address.ZipCode) ? "00000" : address.ZipCode!.Trim());
    }

    private static string? NullIfWhite(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string CustomerKey(string ownerId)
    {
        var hash = Sha256Hex(ownerId);
        return $"esw{hash[..40]}";
    }

    private static string OrderReference(EshopOrder order) =>
        order.OrderDate.UtcTicks.ToString(CultureInfo.InvariantCulture);

    private static string BuildOrderInvoiceId(EshopOrder order) =>
        $"ESW-{order.Id}-{OrderReference(order)}";

    private static string BuildOrderCustomId(EshopOrder order) =>
        $"ESW-ORDER-{order.Id}-{OrderReference(order)}";

    private static string BuildRefundCustomId(EshopOrder order, string key)
    {
        var candidate = $"ESW-R-{order.Id}-{OrderReference(order)}-{key}";
        if (candidate.Length <= 127)
        {
            return candidate;
        }
        return $"ESW-R-{order.Id}-{OrderReference(order)}-{Sha256Hex(key)[..24]}";
    }

    private static string BuildRequestId(string seed) =>
        seed.Length <= 108 ? seed : Sha256Hex(seed);

    private static string Sha256Hex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string FormatAmount(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal? ParseMoney(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static bool TryParseIsoDate(string value, out DateTimeOffset parsed)
    {
        parsed = default;
        if (!value.Contains('T'))
        {
            return false;
        }
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out parsed);
    }

    private static bool TryParseOrderIdFromReference(string? value, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        var text = value.Trim();
        if (text.StartsWith("ESW-ORDER-", StringComparison.OrdinalIgnoreCase))
        {
            text = text["ESW-ORDER-".Length..];
        }
        else if (text.StartsWith("ESW-R-", StringComparison.OrdinalIgnoreCase))
        {
            text = text["ESW-R-".Length..];
        }
        else if (text.StartsWith("ESW-", StringComparison.OrdinalIgnoreCase))
        {
            text = text["ESW-".Length..];
        }
        var token = text.Split('-', 2)[0];
        return int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out orderId) && orderId > 0;
    }

    private static string TransactionKey(TransactionDetails transaction)
    {
        var info = transaction.TransactionInfo;
        return string.Join(
            '|',
            info?.TransactionId ?? string.Empty,
            info?.TransactionEventCode ?? string.Empty,
            info?.TransactionInitiationDate ?? string.Empty,
            info?.PaypalReferenceId ?? string.Empty,
            info?.InvoiceId ?? string.Empty,
            info?.CustomField ?? string.Empty);
    }

    private static void AddMapping(Dictionary<string, int> map, string? payPalId, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(payPalId) && !map.ContainsKey(payPalId!))
        {
            map[payPalId!] = orderId;
        }
    }

    private sealed record ResolvedCard(
        string Name,
        string Number,
        string Expiry,
        string SecurityCode,
        PayPalAddress BillingAddress);
}
















