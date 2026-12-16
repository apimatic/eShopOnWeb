using System;
using System.Collections.Concurrent;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using PayPalAddress = PayPalServerSdk.Models.Address;
using PayPalError = PayPalServerSdk.Models.Error;
using PayPalOrder = PayPalServerSdk.Models.Order;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using PaymentMethod = Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate.PaymentMethod;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly TimeSpan TotalCallBudget = TimeSpan.FromSeconds(60);
    private const int MaxReconciliationPages = 200;
    private const int ReconciliationPageSize = 500;

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalServerSdkClient paypal,
        IOptions<PayPalOptions> options, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<OrderDto> CreateOrderAsync(string caller, CreateOrderInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(caller))
        {
            throw new PaymentOperationException("Authentication is required.", 401, "UNAUTHENTICATED");
        }

        var itemInputs = (input.Items ?? input.OrderItems ?? new List<CreateOrderItemInput>())
            .Select(i => new
            {
                CatalogItemId = i.CatalogItemId > 0 ? i.CatalogItemId : (i.ProductId ?? 0),
                Quantity = i.Quantity > 0 ? i.Quantity : (i.Units ?? 0)
            })
            .ToList();

        if (itemInputs.Count == 0)
        {
            throw new PaymentOperationException("At least one order item is required.", 400, "INVALID_ORDER_ITEMS");
        }

        if (itemInputs.Any(i => i.CatalogItemId <= 0 || i.Quantity <= 0))
        {
            throw new PaymentOperationException(
                "Each order item requires a positive catalogItemId and quantity.", 400, "INVALID_ORDER_ITEMS");
        }

        var ids = itemInputs.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _db.CatalogItems
            .Where(c => ids.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(
                $"Catalog item(s) not found: {string.Join(", ", missing)}.", 404, "CATALOG_ITEM_NOT_FOUND");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in itemInputs)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var picture = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, picture);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var ship = input.ShippingAddress;
        var address = new Address(
            string.IsNullOrWhiteSpace(ship?.Street) ? "123 Main St." : ship!.Street!,
            string.IsNullOrWhiteSpace(ship?.City) ? "Kent" : ship!.City!,
            string.IsNullOrWhiteSpace(ship?.State) ? "OH" : ship!.State!,
            string.IsNullOrWhiteSpace(ship?.Country) ? "United States" : ship!.Country!,
            string.IsNullOrWhiteSpace(ship?.ZipCode) ? "44240" : ship!.ZipCode!);

        var order = new Order(caller, address, orderItems);
        order.SetCurrency(_options.Currency);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for {BuyerId} total {Total} {Currency}",
            order.Id, caller, order.Total(), order.Currency);

        return ToOrderDto(order, Array.Empty<RefundRecord>());
    }

    public async Task<OrderDto> PayOrderAsync(string caller, int orderId, PayOrderInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(caller))
        {
            throw new PaymentOperationException("Authentication is required.", 401, "UNAUTHENTICATED");
        }

        var gate = LockFor(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || order.BuyerId != caller)
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            if (order.PaymentState is OrderPaymentState.Authorized or OrderPaymentState.Fulfilled
                or OrderPaymentState.PartiallyRefunded or OrderPaymentState.Refunded)
            {
                return ToOrderDto(order, await LoadRefundsAsync(orderId, cancellationToken));
            }

            if (order.PaymentState == OrderPaymentState.Cancelled)
            {
                throw new PaymentOperationException("Order has been cancelled.", 409, "ORDER_CANCELLED");
            }

            var savedCardId = input.PaymentMethodId ?? input.SavedPaymentMethodId ?? input.SavedCardId;
            CardRequest cardRequest;
            if (savedCardId.HasValue && savedCardId.Value > 0)
            {
                var savedCard = await _db.PaymentMethods
                    .FirstOrDefaultAsync(pm => pm.Id == savedCardId.Value && pm.OwnerId == caller, cancellationToken);
                if (savedCard is null)
                {
                    throw new PaymentOperationException("Saved payment method not found.", 404, "PAYMENT_METHOD_NOT_FOUND");
                }

                cardRequest = new CardRequest { VaultId = savedCard.PayPalTokenId };
            }
            else
            {
                var nestedCard = input.Card;
                var card = NormalizeCard(nestedCard, input);
                var billingAddress = BuildPayPalAddress(
                    nestedCard?.BillingAddress ?? input.BillingAddress, order.ShipToAddress);
                cardRequest = new CardRequest
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = billingAddress
                };
            }

            var currency = order.Currency ?? _options.Currency;
            var amount = order.Total();
            var amountString = FormatAmount(amount);
            var payPalRequestId = $"eshop-{order.PaymentNonce}-auth";

            var claimResult = await TryAcquireClaimAsync($"pay:{orderId}", "pay", orderId, payPalRequestId,
                cancellationToken);
            if (!claimResult.acquired)
            {
                var existingClaim = claimResult.claim!;
                var refreshed = await LoadOrderAsync(orderId, cancellationToken);
                if (refreshed is not null && refreshed.PaymentState is OrderPaymentState.Authorized
                    or OrderPaymentState.Fulfilled or OrderPaymentState.PartiallyRefunded or OrderPaymentState.Refunded)
                {
                    return ToOrderDto(refreshed, await LoadRefundsAsync(orderId, cancellationToken));
                }

                if (existingClaim.Status == "Unknown" && !string.IsNullOrEmpty(refreshed?.PayPalOrderId))
                {
                    var authorization = await TryFindAuthorizationInOrderAsync(refreshed!.PayPalOrderId!,
                        cancellationToken);
                    if (authorization is not null && !string.IsNullOrEmpty(authorization.Id))
                    {
                        await ApplyAuthorizationAsync(refreshed, existingClaim, refreshed.PayPalOrderId!,
                            authorization, null, currency, amount, cancellationToken);
                        return ToOrderDto(refreshed, await LoadRefundsAsync(orderId, cancellationToken));
                    }

                    _db.PaymentClaims.Remove(existingClaim);
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new PaymentOperationException(
                        "The previous payment attempt did not complete; retry the pay request.", 409,
                        "PAYMENT_RETRY_REQUIRED");
                }

                throw new PaymentOperationException("Payment is already in progress for this order.", 409,
                    "PAYMENT_IN_PROGRESS");
            }

            var claim = claimResult.claim!;
            try
            {
                var payPalOrderId = order.PayPalOrderId;
                if (string.IsNullOrEmpty(payPalOrderId))
                {
                    PayPalOrder created;
                    try
                    {
                        created = await Bounded(ct => _paypal.Orders.CreateOrder(
                            BuildCreateOrderRequest(order, currency, amountString), cancellationToken: ct),
                            cancellationToken);
                    }
                    catch (SdkTimeoutException ex)
                    {
                        try
                        {
                            created = await SettleCreateOrderAsync(order, currency, amountString, cancellationToken, ex);
                        }
                        catch (PaymentOperationException)
                        {
                            await MarkClaimUnknownAsync(claim, cancellationToken);
                            throw;
                        }
                    }
                    catch (SdkConnectionException ex)
                    {
                        try
                        {
                            created = await SettleCreateOrderAsync(order, currency, amountString, cancellationToken, ex);
                        }
                        catch (PaymentOperationException)
                        {
                            await MarkClaimUnknownAsync(claim, cancellationToken);
                            throw;
                        }
                    }
                    catch (ResponseDeserializationException ex)
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw MapDeserialization("create order", ex);
                    }
                    catch (AuthSchemeException ex)
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw MapAuth(ex);
                    }
                    catch (Exception ex) when (MapCreateOrderError(ex) is { } mapped)
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw mapped;
                    }

                    if (string.IsNullOrWhiteSpace(created.Id))
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw new PaymentOperationException(
                            "PayPal did not return an order id.", 502, "PAYPAL_INVALID_RESPONSE");
                    }

                    payPalOrderId = created.Id;
                    order.SetPayPalOrderId(payPalOrderId);
                    await _db.SaveChangesAsync(cancellationToken);
                }

                OrderAuthorizeResponse authorizeResponse;
                try
                {
                    authorizeResponse = await Bounded(ct => _paypal.Orders.AuthorizeOrder(
                        new AuthorizeOrderRequest
                        {
                            Id = payPalOrderId!,
                            PayPalRequestId = payPalRequestId,
                            Prefer = "return=representation",
                            Body = new OrderAuthorizeRequest
                            {
                                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
                            }
                        }, cancellationToken: ct), cancellationToken);
                }
                catch (SdkTimeoutException ex)
                {
                    var settled = await TryFindAuthorizationInOrderAsync(payPalOrderId!, cancellationToken);
                    if (settled is not null && !string.IsNullOrEmpty(settled.Id))
                    {
                        await ApplyAuthorizationAsync(order, claim, payPalOrderId!, settled, null, currency, amount,
                            cancellationToken);
                        return ToOrderDto(order, await LoadRefundsAsync(orderId, cancellationToken));
                    }

                    await MarkClaimUnknownAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        $"PayPal authorization outcome is unknown for order {orderId}; retry the pay request to settle.",
                        504, "PAYPAL_OUTCOME_UNKNOWN", innerException: ex);
                }
                catch (SdkConnectionException ex)
                {
                    var settled = await TryFindAuthorizationInOrderAsync(payPalOrderId!, cancellationToken);
                    if (settled is not null && !string.IsNullOrEmpty(settled.Id))
                    {
                        await ApplyAuthorizationAsync(order, claim, payPalOrderId!, settled, null, currency, amount,
                            cancellationToken);
                        return ToOrderDto(order, await LoadRefundsAsync(orderId, cancellationToken));
                    }

                    await MarkClaimUnknownAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        $"PayPal authorization outcome is unknown for order {orderId}; retry the pay request to settle.",
                        504, "PAYPAL_OUTCOME_UNKNOWN", innerException: ex);
                }
                catch (ResponseDeserializationException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw MapDeserialization("authorize payment", ex);
                }
                catch (AuthSchemeException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw MapAuth(ex);
                }
                catch (Exception ex) when (MapAuthorizeOrderError(ex) is { } mapped)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw mapped;
                }

                if (authorizeResponse.Status == OrderStatus.PayerActionRequired ||
                    authorizeResponse.Links?.Any(l => string.Equals(l.Rel, "payer-action",
                        StringComparison.OrdinalIgnoreCase)) == true)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        "PayPal requires the shopper to approve this card payment in a browser. This integration does not build an approval round-trip.",
                        409, "PAYPAL_BROWSER_APPROVAL_REQUIRED", requiresBrowserApproval: true);
                }

                var authorization = FindAuthorization(authorizeResponse.PurchaseUnits);
                if (authorization is null || string.IsNullOrEmpty(authorization.Id))
                {
                    authorization = await TryFindAuthorizationInOrderAsync(payPalOrderId!, cancellationToken);
                }

                if (authorization is null || string.IsNullOrEmpty(authorization.Id))
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        "PayPal did not return an authorization for the order.", 502, "PAYPAL_INVALID_RESPONSE");
                }

                await ApplyAuthorizationAsync(order, claim, payPalOrderId!, authorization,
                    authorizeResponse.Status?.ToString(), currency, amount, cancellationToken);
                return ToOrderDto(order, await LoadRefundsAsync(orderId, cancellationToken));
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw MapUnexpected("pay order", ex);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            if (order.PaymentState is OrderPaymentState.Fulfilled or OrderPaymentState.PartiallyRefunded
                or OrderPaymentState.Refunded)
            {
                return ToOrderDto(order, await LoadRefundsAsync(orderId, cancellationToken));
            }

            if (order.PaymentState == OrderPaymentState.Cancelled)
            {
                throw new PaymentOperationException("A cancelled order cannot be fulfilled.", 409, "ORDER_CANCELLED");
            }

            if (order.PaymentState != OrderPaymentState.Authorized || string.IsNullOrEmpty(order.AuthorizationId))
            {
                throw new PaymentOperationException("Order has not been authorized for payment.", 409,
                    "ORDER_NOT_AUTHORIZED");
            }

            var claimResult = await TryAcquireClaimAsync($"fulfil:{orderId}", "fulfil", orderId,
                $"eshop-{order.PaymentNonce}-capture", cancellationToken);
            if (!claimResult.acquired)
            {
                var existingClaim = claimResult.claim!;
                var refreshed = await LoadOrderAsync(orderId, cancellationToken);
                if (refreshed is not null && refreshed.PaymentState is OrderPaymentState.Fulfilled
                    or OrderPaymentState.PartiallyRefunded or OrderPaymentState.Refunded)
                {
                    return ToOrderDto(refreshed, await LoadRefundsAsync(orderId, cancellationToken));
                }

                if (existingClaim.Status == "Unknown")
                {
                    var settledCapture = await TrySettleCaptureAsync(refreshed!, cancellationToken);
                    if (settledCapture is not null)
                    {
                        return await ApplyCaptureAsync(refreshed!, existingClaim, settledCapture, cancellationToken);
                    }
                }

                throw new PaymentOperationException("Fulfilment is already in progress for this order.", 409,
                    "FULFILMENT_IN_PROGRESS");
            }

            var claim = claimResult.claim!;
            var currency = order.Currency ?? _options.Currency;
            var amount = order.Total();
            var authId = order.AuthorizationId;

            try
            {
                string? authStatus = order.AuthorizationStatus;
                DateTimeOffset? expiresAt = order.AuthorizationExpiresAt;

                try
                {
                    var currentAuthorization = await Bounded(ct => _paypal.Payments.GetAuthorizedPayment(
                        new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: ct),
                        cancellationToken);

                    authStatus = currentAuthorization.Status?.ToString() ?? authStatus;
                    expiresAt = ParseDate(currentAuthorization.ExpirationTime) ?? expiresAt;
                    var currentAmount = TryParseAmount(currentAuthorization.Amount?.Value, out var parsed)
                        ? parsed
                        : order.AuthorizedAmount ?? amount;
                    order.UpdateAuthorization(currentAuthorization.Id ?? authId, authStatus, expiresAt, currentAmount);
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (SdkTimeoutException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        "PayPal did not answer while checking the authorization. Retry fulfilment.", 504,
                        "PAYPAL_TIMEOUT", innerException: ex);
                }
                catch (SdkConnectionException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        "Could not reach PayPal while checking the authorization. Retry fulfilment.", 502,
                        "PAYPAL_CONNECTION", innerException: ex);
                }
                catch (ResponseDeserializationException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw MapDeserialization("get authorization", ex);
                }
                catch (AuthSchemeException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw MapAuth(ex);
                }
                catch (Exception ex) when (MapGetAuthorizedError(ex) is { } mapped)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        $"Unable to load authorization {authId} for order {orderId}: {mapped.Message} Operator action required: this authorization is no longer usable; do not fulfil the order and contact the customer.",
                        409, "AUTHORIZATION_UNAVAILABLE", innerException: mapped);
                }

                if (authStatus is "VOIDED" or "DENIED")
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        $"Authorization {order.AuthorizationId} for order {orderId} is {authStatus} and can no longer be captured. Operator action required: do not fulfil the order; cancel it or contact the customer.",
                        409, "AUTHORIZATION_NOT_CAPTURABLE");
                }

                CapturedPayment? capture = null;
                if (authStatus is "CAPTURED" or "PARTIALLY_CAPTURED")
                {
                    capture = await TrySettleCaptureAsync(order, cancellationToken);
                    if (capture is null)
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw new PaymentOperationException(
                            $"Authorization {order.AuthorizationId} for order {orderId} is already {authStatus} but the capture could not be read from PayPal. Operator action required: inspect the PayPal transaction and refund or reconcile manually.",
                            409, "AUTHORIZATION_ALREADY_CAPTURED");
                    }
                }

                if (capture is null && expiresAt.HasValue && expiresAt.Value <= DateTimeOffset.UtcNow.AddSeconds(5))
                {
                    await RenewAuthorizationOrThrowAsync(order, currency, amount, cancellationToken);
                }

                for (var attempt = 0; capture is null && attempt < 2; attempt++)
                {
                    try
                    {
                        var currentAuthId = order.AuthorizationId!;
                        capture = await CaptureAsync(order, currentAuthId, currency, amount, cancellationToken);
                    }
                    catch (SdkTimeoutException ex)
                    {
                        capture = await TrySettleCaptureAsync(order, cancellationToken);
                        if (capture is null)
                        {
                            await MarkClaimUnknownAsync(claim, cancellationToken);
                            throw new PaymentOperationException(
                                $"PayPal capture outcome is unknown for order {orderId}; retry fulfilment to settle.",
                                504, "PAYPAL_OUTCOME_UNKNOWN", innerException: ex);
                        }
                    }
                    catch (SdkConnectionException ex)
                    {
                        capture = await TrySettleCaptureAsync(order, cancellationToken);
                        if (capture is null)
                        {
                            await MarkClaimUnknownAsync(claim, cancellationToken);
                            throw new PaymentOperationException(
                                $"PayPal capture outcome is unknown for order {orderId}; retry fulfilment to settle.",
                                504, "PAYPAL_OUTCOME_UNKNOWN", innerException: ex);
                        }
                    }
                    catch (ResponseDeserializationException ex)
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw MapDeserialization("capture payment", ex);
                    }
                    catch (AuthSchemeException ex)
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw MapAuth(ex);
                    }
                    catch (Exception ex) when (MapCaptureError(ex) is { } mapped)
                    {
                        if (attempt == 0 && IsLikelyStaleCaptureError(ex))
                        {
                            await RenewAuthorizationOrThrowAsync(order, currency, amount, cancellationToken);
                            continue;
                        }

                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw mapped;
                    }
                }

                if (capture is null)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException("PayPal did not return a capture.", 502,
                        "PAYPAL_INVALID_RESPONSE");
                }

                return await ApplyCaptureAsync(order, claim, capture, cancellationToken);
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw MapUnexpected("fulfil order", ex);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            if (order.PaymentState == OrderPaymentState.Cancelled)
            {
                return ToOrderDto(order, await LoadRefundsAsync(orderId, cancellationToken));
            }

            if (order.PaymentState is OrderPaymentState.Fulfilled or OrderPaymentState.PartiallyRefunded
                or OrderPaymentState.Refunded)
            {
                throw new PaymentOperationException(
                    "A fulfilled order cannot be cancelled; refund the captured payment instead.", 409,
                    "ORDER_ALREADY_FULFILLED");
            }

            if (order.PaymentState == OrderPaymentState.AwaitingPayment ||
                string.IsNullOrEmpty(order.AuthorizationId))
            {
                order.MarkCancelled();
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Cancelled unpaid order {OrderId}", orderId);
                return ToOrderDto(order, await LoadRefundsAsync(orderId, cancellationToken));
            }

            var claimResult = await TryAcquireClaimAsync($"cancel:{orderId}", "cancel", orderId,
                $"eshop-{order.PaymentNonce}-void", cancellationToken);
            if (!claimResult.acquired)
            {
                var existingClaim = claimResult.claim!;
                var refreshed = await LoadOrderAsync(orderId, cancellationToken);
                if (refreshed is not null && refreshed.PaymentState == OrderPaymentState.Cancelled)
                {
                    return ToOrderDto(refreshed, await LoadRefundsAsync(orderId, cancellationToken));
                }

                if (existingClaim.Status == "Unknown")
                {
                    var settled = await TryGetAuthorizationAsync(refreshed!.AuthorizationId!, cancellationToken);
                    if (settled?.Status == AuthorizationStatus.Voided)
                    {
                        refreshed.MarkCancelled();
                        existingClaim.Status = "Completed";
                        existingClaim.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(cancellationToken);
                        return ToOrderDto(refreshed, await LoadRefundsAsync(orderId, cancellationToken));
                    }
                }

                throw new PaymentOperationException("Cancellation is already in progress for this order.", 409,
                    "CANCELLATION_IN_PROGRESS");
            }

            var claim = claimResult.claim!;
            var authId = order.AuthorizationId!;
            try
            {
                PaymentAuthorization voided;
                try
                {
                    voided = await Bounded(ct => _paypal.Payments.VoidPayment(
                        new VoidPaymentRequest
                        {
                            AuthorizationId = authId,
                            PayPalRequestId = $"eshop-{order.PaymentNonce}-void",
                            Prefer = "return=representation"
                        }, cancellationToken: ct), cancellationToken);
                }
                catch (SdkTimeoutException ex)
                {
                    var settled = await TryGetAuthorizationAsync(authId, cancellationToken);
                    if (settled?.Status == AuthorizationStatus.Voided)
                    {
                        return await ApplyVoidAsync(order, claim, settled, cancellationToken);
                    }

                    await MarkClaimUnknownAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        $"PayPal cancellation outcome is unknown for order {orderId}; retry cancel to settle.",
                        504, "PAYPAL_OUTCOME_UNKNOWN", innerException: ex);
                }
                catch (SdkConnectionException ex)
                {
                    var settled = await TryGetAuthorizationAsync(authId, cancellationToken);
                    if (settled?.Status == AuthorizationStatus.Voided)
                    {
                        return await ApplyVoidAsync(order, claim, settled, cancellationToken);
                    }

                    await MarkClaimUnknownAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        $"PayPal cancellation outcome is unknown for order {orderId}; retry cancel to settle.",
                        504, "PAYPAL_OUTCOME_UNKNOWN", innerException: ex);
                }
                catch (ResponseDeserializationException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw MapDeserialization("void payment", ex);
                }
                catch (AuthSchemeException ex)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw MapAuth(ex);
                }
                catch (Exception ex) when (MapVoidError(ex) is { } mapped)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new PaymentOperationException(
                        $"Unable to release the hold on order {orderId}: {mapped.Message} Operator action required: inspect the authorization in PayPal before retrying.",
                        409, "AUTHORIZATION_VOID_FAILED", innerException: mapped);
                }

                return await ApplyVoidAsync(order, claim, voided, cancellationToken);
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw MapUnexpected("cancel order", ex);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RefundDto> RefundOrderAsync(string caller, bool isAdmin, int orderId, RefundOrderInput input,
        CancellationToken cancellationToken = default)
    {
        var gate = LockFor(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || (!isAdmin && order.BuyerId != caller))
            {
                throw new PaymentOperationException("Order not found.", 404, "ORDER_NOT_FOUND");
            }

            var idempotencyKey = input.IdempotencyKey?.Trim();
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw new PaymentOperationException("An idempotency key is required for refunds.", 400,
                    "IDEMPOTENCY_KEY_REQUIRED");
            }

            if (idempotencyKey.Length > 256)
            {
                throw new PaymentOperationException("The idempotency key is too long.", 400,
                    "IDEMPOTENCY_KEY_INVALID");
            }

            if (order.PaymentState is not (OrderPaymentState.Fulfilled or OrderPaymentState.PartiallyRefunded
                or OrderPaymentState.Refunded) || string.IsNullOrEmpty(order.CaptureId))
            {
                throw new PaymentOperationException(
                    "Only a fulfilled order with a captured payment can be refunded.", 409,
                    "ORDER_NOT_FULFILLED");
            }

            var claimKey = $"{orderId}:{idempotencyKey}";
            var existing = await _db.RefundRecords.FirstOrDefaultAsync(r => r.ClaimKey == claimKey,
                cancellationToken);
            if (existing is not null)
            {
                return await HandleExistingRefundAsync(order, existing, input, cancellationToken);
            }

            var capturedAmount = order.CapturedAmount ?? 0m;
            var remaining = capturedAmount - order.RefundedAmount;
            if (remaining <= 0m)
            {
                throw new PaymentOperationException("Order has already been fully refunded.", 409,
                    "ORDER_FULLY_REFUNDED");
            }

            var amount = input.Amount ?? remaining;
            if (amount <= 0m)
            {
                throw new PaymentOperationException("Refund amount must be greater than zero.", 400,
                    "INVALID_REFUND_AMOUNT");
            }

            if (amount > remaining)
            {
                throw new PaymentOperationException(
                    $"Refund amount {FormatAmount(amount)} exceeds the remaining refundable amount {FormatAmount(remaining)}.",
                    400, "REFUND_EXCEEDS_CAPTURED");
            }

            var currency = order.Currency ?? _options.Currency;
            var payPalRequestId = BuildPayPalRefundRequestId(order.CaptureId!, idempotencyKey);
            var record = new RefundRecord
            {
                ClaimKey = claimKey,
                OrderId = orderId,
                IdempotencyKey = idempotencyKey,
                PayPalRequestId = payPalRequestId,
                Amount = amount,
                Currency = currency,
                Status = "Pending",
                CreatedAt = DateTimeOffset.UtcNow
            };

            _db.RefundRecords.Add(record);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(record).State = EntityState.Detached;
                existing = await _db.RefundRecords.AsNoTracking()
                    .FirstOrDefaultAsync(r => r.ClaimKey == claimKey, cancellationToken);
                if (existing is not null)
                {
                    return await HandleExistingRefundAsync(order, existing, input, cancellationToken);
                }

                throw;
            }

            return await ExecuteRefundAsync(order, record, input.NoteToPayer, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<OrderDto>> GetMyOrdersAsync(string caller,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(caller))
        {
            throw new PaymentOperationException("Authentication is required.", 401, "UNAUTHENTICATED");
        }

        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == caller)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = await _db.RefundRecords
            .Where(r => orderIds.Contains(r.OrderId))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        return orders
            .Select(o => ToOrderDto(o, refunds.Where(r => r.OrderId == o.Id)))
            .ToList();
    }

    public async Task<PaymentMethodDto> SavePaymentMethodAsync(string caller, SavePaymentMethodInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(caller))
        {
            throw new PaymentOperationException("Authentication is required.", 401, "UNAUTHENTICATED");
        }

        var nestedCard = input.Card;
        var card = NormalizeCard(nestedCard, input);
        var billingAddress = BuildPayPalAddress(nestedCard?.BillingAddress ?? input.BillingAddress, null);

        var request = new CreatePaymentTokenRequest
        {
            PayPalRequestId = $"eshop-vault-{Guid.NewGuid():N}",
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = billingAddress
                    }
                }
            }
        };

        PaymentTokenResponse response;
        try
        {
            response = await Bounded(ct => _paypal.Vault.CreatePaymentToken(request, cancellationToken: ct),
                cancellationToken);
        }
        catch (SdkTimeoutException ex)
        {
            throw new PaymentOperationException("PayPal timed out while saving the card. Retry the request.", 504,
                "PAYPAL_TIMEOUT", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PaymentOperationException("Could not reach PayPal while saving the card. Retry the request.", 502,
                "PAYPAL_CONNECTION", innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("create payment token", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth(ex);
        }
        catch (Exception ex) when (MapCreateTokenError(ex) is { } mapped)
        {
            throw mapped;
        }

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException("PayPal did not return a payment token id.", 502,
                "PAYPAL_INVALID_RESPONSE");
        }

        var cardDetails = response.PaymentSource?.Card;
        var last4 = cardDetails?.LastDigits ?? Last4(card.Number);
        var brand = cardDetails?.Brand?.ToString() ?? "CARD";
        var expiry = cardDetails?.Expiry ?? card.Expiry;
        var name = cardDetails?.Name ?? card.Name;

        var paymentMethod = new PaymentMethod(caller, response.Id, last4, brand, expiry, name);
        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Saved payment method {PaymentMethodId} for {OwnerId} ({Brand} ending {Last4})",
            paymentMethod.Id, caller, brand, last4);

        return ToPaymentMethodDto(paymentMethod);
    }

    public async Task<IReadOnlyList<PaymentMethodDto>> ListPaymentMethodsAsync(string caller,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(caller))
        {
            throw new PaymentOperationException("Authentication is required.", 401, "UNAUTHENTICATED");
        }

        var methods = await _db.PaymentMethods
            .Where(pm => pm.OwnerId == caller)
            .OrderByDescending(pm => pm.CreatedAt)
            .ToListAsync(cancellationToken);

        return methods.Select(ToPaymentMethodDto).ToList();
    }

    public async Task DeletePaymentMethodAsync(string caller, int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(caller))
        {
            throw new PaymentOperationException("Authentication is required.", 401, "UNAUTHENTICATED");
        }

        var paymentMethod = await _db.PaymentMethods
            .FirstOrDefaultAsync(pm => pm.Id == paymentMethodId && pm.OwnerId == caller, cancellationToken);
        if (paymentMethod is null)
        {
            throw new PaymentOperationException("Saved payment method not found.", 404, "PAYMENT_METHOD_NOT_FOUND");
        }

        try
        {
            await BoundedVoid(ct => _paypal.Vault.DeletePaymentToken(
                new DeletePaymentTokenRequest { Id = paymentMethod.PayPalTokenId }, cancellationToken: ct),
                cancellationToken);
        }
        catch (SdkTimeoutException ex)
        {
            throw new PaymentOperationException("PayPal timed out while deleting the card. Retry the request.", 504,
                "PAYPAL_TIMEOUT", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PaymentOperationException("Could not reach PayPal while deleting the card. Retry the request.",
                502, "PAYPAL_CONNECTION", innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("delete payment token", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth(ex);
        }
        catch (Exception ex) when (MapDeleteTokenError(ex) is { } mapped)
        {
            if (mapped.StatusCode == 404)
            {
                // The token is already gone at PayPal; remove the local reference as well.
            }
            else
            {
                throw mapped;
            }
        }

        _db.PaymentMethods.Remove(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted payment method {PaymentMethodId} for {OwnerId}", paymentMethodId, caller);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from >= to)
        {
            throw new PaymentOperationException("The reconciliation 'from' value must be earlier than 'to'.", 400,
                "INVALID_RECONCILIATION_RANGE");
        }

        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.OrderDate >= from && o.OrderDate <= to)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = await _db.RefundRecords
            .Where(r => orderIds.Contains(r.OrderId))
            .ToListAsync(cancellationToken);

        var paymentOrders = orders
            .Where(o => !string.IsNullOrEmpty(o.PayPalOrderId) ||
                        !string.IsNullOrEmpty(o.AuthorizationId) ||
                        !string.IsNullOrEmpty(o.CaptureId) ||
                        o.PaymentState != OrderPaymentState.AwaitingPayment)
            .ToList();

        var fetched = await FetchPayPalTransactionsAsync(from, to, cancellationToken);
        var report = new ReconciliationReport
        {
            From = from.ToString("O", CultureInfo.InvariantCulture),
            To = to.ToString("O", CultureInfo.InvariantCulture),
            PaypalTransactionCount = fetched.Transactions.Count,
            PagesFetched = fetched.PagesFetched,
            TotalPages = fetched.TotalPages,
            Truncated = fetched.Truncated
        };

        var matchedOrderIds = new HashSet<int>();
        foreach (var info in fetched.Transactions)
        {
            var transaction = new PayPalTransactionDto
            {
                TransactionId = info.TransactionId,
                InvoiceId = info.InvoiceId,
                CustomField = info.CustomField,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                Amount = info.TransactionAmount?.Value,
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = info.FeeAmount?.Value,
                InitiationDate = info.TransactionInitiationDate,
                UpdatedDate = info.TransactionUpdatedDate
            };

            var matchedOrder = paymentOrders.FirstOrDefault(o => TransactionMatchesOrder(info, o, refunds));
            if (matchedOrder is not null)
            {
                transaction.MatchedOrderId = matchedOrder.Id;
                matchedOrderIds.Add(matchedOrder.Id);
                report.MatchedTransactions.Add(transaction);
            }
            else
            {
                report.UnmatchedPaypalTransactions.Add(transaction);
            }

            report.PaypalTransactions.Add(transaction);
        }

        foreach (var order in paymentOrders)
        {
            var orderTransactions = report.PaypalTransactions
                .Where(t => t.MatchedOrderId == order.Id && !string.IsNullOrEmpty(t.TransactionId))
                .Select(t => t.TransactionId!)
                .Distinct()
                .ToList();

            var orderDto = new ReconciliationOrderDto
            {
                OrderId = order.Id,
                PaymentState = order.PaymentState.ToString(),
                Currency = order.Currency,
                Total = order.Total(),
                CapturedAmount = order.CapturedAmount,
                RefundedAmount = order.RefundedAmount,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId,
                MatchedTransactionIds = orderTransactions
            };

            report.EshopOrders.Add(orderDto);
            if (!matchedOrderIds.Contains(order.Id))
            {
                report.UnmatchedOrders.Add(orderDto);
            }
        }

        _logger.LogInformation(
            "Reconciliation {From} to {To}: {PayPalCount} PayPal transactions, {Matched} matched, {UnmatchedPayPal} unmatched PayPal, {UnmatchedOrders} unmatched eShop orders, truncated={Truncated}",
            report.From, report.To, report.PaypalTransactionCount, report.MatchedTransactions.Count,
            report.UnmatchedPaypalTransactions.Count, report.UnmatchedOrders.Count, report.Truncated);

        return report;
    }

    private async Task<RefundDto> HandleExistingRefundAsync(Order order, RefundRecord existing,
        RefundOrderInput input, CancellationToken cancellationToken)
    {
        if (string.Equals(existing.Status, "Completed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(existing.PayPalRefundId))
        {
            return ToRefundDto(order, existing);
        }

        if (string.Equals(existing.Status, "Pending", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                "A refund with this idempotency key is already in progress.", 409, "REFUND_IN_PROGRESS");
        }

        if (string.Equals(existing.Status, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteRefundAsync(order, existing, input.NoteToPayer, cancellationToken);
        }

        throw new PaymentOperationException(
            "A refund with this idempotency key could not be completed; use a new idempotency key to retry.",
            409, "REFUND_FAILED");
    }

    private async Task<RefundDto> ExecuteRefundAsync(Order order, RefundRecord record, string? noteToPayer,
        CancellationToken cancellationToken)
    {
        var currency = record.Currency;
        var capturedAmount = order.CapturedAmount ?? 0m;
        var isFullOriginalRefund = record.Amount == capturedAmount && order.RefundedAmount == 0m;

        RefundRequest? body = null;
        if (!isFullOriginalRefund)
        {
            body = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatAmount(record.Amount) },
                CustomId = OrderReference(order),
                NoteToPayer = string.IsNullOrWhiteSpace(noteToPayer) ? null : noteToPayer
            };
        }

        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = order.CaptureId!,
            PayPalRequestId = record.PayPalRequestId,
            Prefer = "return=representation",
            Body = body
        };

        try
        {
            Refund refund;
            try
            {
                refund = await Bounded(ct => _paypal.Payments.RefundCapturedPayment(request, cancellationToken: ct),
                    cancellationToken);
            }
            catch (SdkTimeoutException ex)
            {
                refund = await RetryRefundWithSameKeyAsync(request, cancellationToken, ex);
            }
            catch (SdkConnectionException ex)
            {
                refund = await RetryRefundWithSameKeyAsync(request, cancellationToken, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                await DeleteRefundRecordAsync(record, cancellationToken);
                throw MapDeserialization("refund payment", ex);
            }
            catch (AuthSchemeException ex)
            {
                await DeleteRefundRecordAsync(record, cancellationToken);
                throw MapAuth(ex);
            }
            catch (Exception ex) when (MapRefundError(ex) is { } mapped)
            {
                await DeleteRefundRecordAsync(record, cancellationToken);
                throw mapped;
            }

            var status = refund.Status?.ToString() ?? "COMPLETED";
            if (string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                await DeleteRefundRecordAsync(record, cancellationToken);
                throw new PaymentOperationException($"PayPal refund ended with status {status}.", 502,
                    "REFUND_FAILED");
            }

            if (string.IsNullOrWhiteSpace(refund.Id))
            {
                await DeleteRefundRecordAsync(record, cancellationToken);
                throw new PaymentOperationException("PayPal did not return a refund id.", 502,
                    "PAYPAL_INVALID_RESPONSE");
            }

            record.PayPalRefundId = refund.Id;
            record.Status = status;
            record.CompletedAt = DateTimeOffset.UtcNow;
            order.ApplyRefund(record.Amount);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Refunded {Amount} {Currency} on order {OrderId} (refund {RefundId})",
                record.Amount, currency, order.Id, refund.Id);

            return ToRefundDto(order, record);
        }
        catch (PaymentOperationException ex) when (ex.Code == "PAYPAL_OUTCOME_UNKNOWN")
        {
            var tracked = await _db.RefundRecords.FirstOrDefaultAsync(r => r.ClaimKey == record.ClaimKey,
                cancellationToken);
            if (tracked is not null)
            {
                tracked.Status = "Unknown";
                tracked.CompletedAt = null;
                await _db.SaveChangesAsync(cancellationToken);
            }

            throw;
        }
        catch (PaymentOperationException ex) when (ex.Code == "PAYPAL_ERROR")
        {
            await DeleteRefundRecordAsync(record, cancellationToken);
            throw;
        }
        catch (PaymentOperationException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await DeleteRefundRecordAsync(record, cancellationToken);
            throw MapUnexpected("refund order", ex);
        }
    }

    private async Task<Refund> RetryRefundWithSameKeyAsync(RefundCapturedPaymentRequest request,
        CancellationToken cancellationToken, Exception original)
    {
        try
        {
            return await Bounded(ct => _paypal.Payments.RefundCapturedPayment(request, cancellationToken: ct),
                cancellationToken);
        }
        catch (Exception ex) when (ex is SdkTimeoutException or SdkConnectionException)
        {
            throw new PaymentOperationException(
                "PayPal refund outcome is unknown; repeat the refund request with the same idempotency key to settle it.",
                504, "PAYPAL_OUTCOME_UNKNOWN", innerException: original);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("refund payment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth(ex);
        }
        catch (Exception ex) when (MapRefundError(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    private async Task DeleteRefundRecordAsync(RefundRecord record, CancellationToken cancellationToken)
    {
        var tracked = await _db.RefundRecords.FirstOrDefaultAsync(r => r.ClaimKey == record.ClaimKey,
            cancellationToken);
        if (tracked is not null)
        {
            _db.RefundRecords.Remove(tracked);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<OrderDto> ApplyCaptureAsync(Order order, PaymentClaim claim, CapturedPayment capture,
        CancellationToken cancellationToken)
    {
        var currency = order.Currency ?? _options.Currency;
        var status = capture.Status?.ToString() ?? "COMPLETED";
        if (status is "DECLINED" or "FAILED")
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new PaymentOperationException($"PayPal capture ended with status {status}.", 502,
                "CAPTURE_FAILED");
        }

        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new PaymentOperationException("PayPal did not return a capture id.", 502,
                "PAYPAL_INVALID_RESPONSE");
        }

        var grossValue = capture.SellerReceivableBreakdown?.GrossAmount?.Value ?? capture.Amount?.Value;
        var capturedAmount = TryParseAmount(grossValue, out var parsedGross)
            ? parsedGross
            : order.Total();
        decimal? payPalFee = TryParseAmount(capture.SellerReceivableBreakdown?.PaypalFee?.Value, out var parsedFee)
            ? parsedFee
            : null;
        decimal? netAmount = TryParseAmount(capture.SellerReceivableBreakdown?.NetAmount?.Value, out var parsedNet)
            ? parsedNet
            : null;
        var captureCurrency = capture.SellerReceivableBreakdown?.GrossAmount?.CurrencyCode
                              ?? capture.Amount?.CurrencyCode
                              ?? currency;

        order.MarkFulfilled(capture.Id, status, capturedAmount, payPalFee, netAmount, captureCurrency);
        claim.Status = "Completed";
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Fulfilled order {OrderId}: capture {CaptureId}, captured {Captured}, fee {Fee}, net {Net} {Currency}",
            order.Id, capture.Id, capturedAmount, payPalFee, netAmount, captureCurrency);

        return ToOrderDto(order, await LoadRefundsAsync(order.Id, cancellationToken));
    }

    private async Task<OrderDto> ApplyVoidAsync(Order order, PaymentClaim claim, PaymentAuthorization voided,
        CancellationToken cancellationToken)
    {
        order.UpdateAuthorization(voided.Id ?? order.AuthorizationId!,
            voided.Status?.ToString() ?? AuthorizationStatus.Voided.ToString(),
            ParseDate(voided.ExpirationTime), order.AuthorizedAmount ?? order.Total());
        order.MarkCancelled();
        claim.Status = "Completed";
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Cancelled order {OrderId}; authorization {AuthorizationId} released",
            order.Id, order.AuthorizationId);

        return ToOrderDto(order, await LoadRefundsAsync(order.Id, cancellationToken));
    }

    private async Task RenewAuthorizationOrThrowAsync(Order order, string currency, decimal amount,
        CancellationToken cancellationToken)
    {
        var authId = order.AuthorizationId!;
        try
        {
            var reauthorized = await Bounded(ct => _paypal.Payments.ReauthorizePayment(
                new ReauthorizePaymentRequest
                {
                    AuthorizationId = authId,
                    PayPalRequestId = $"eshop-{order.PaymentNonce}-reauth",
                    Prefer = "return=representation",
                    Body = new ReauthorizeRequest
                    {
                        Amount = new Money { CurrencyCode = currency, Value = FormatAmount(amount) }
                    }
                }, cancellationToken: ct), cancellationToken);

            if (string.IsNullOrWhiteSpace(reauthorized.Id))
            {
                throw new PaymentOperationException(
                    $"Authorization {authId} for order {order.Id} was renewed but PayPal did not return an authorization id. Operator action required: inspect the authorization in PayPal.",
                    409, "AUTHORIZATION_NOT_RENEWABLE");
            }

            var renewedAmount = TryParseAmount(reauthorized.Amount?.Value, out var parsed)
                ? parsed
                : amount;
            order.UpdateAuthorization(reauthorized.Id!, reauthorized.Status?.ToString(),
                ParseDate(reauthorized.ExpirationTime), renewedAmount);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Renewed authorization for order {OrderId}: {OldAuthorizationId} -> {NewAuthorizationId}",
                order.Id, authId, reauthorized.Id);
        }
        catch (PaymentOperationException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SdkTimeoutException ex)
        {
            throw new PaymentOperationException(
                $"PayPal timed out while renewing authorization {authId} for order {order.Id}. Operator action required: retry fulfilment; if it still fails, inspect the authorization in PayPal.",
                504, "PAYPAL_TIMEOUT", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PaymentOperationException(
                $"Could not reach PayPal while renewing authorization {authId} for order {order.Id}. Operator action required: retry fulfilment; if it still fails, inspect the authorization in PayPal.",
                502, "PAYPAL_CONNECTION", innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("reauthorize payment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth(ex);
        }
        catch (Exception ex) when (MapReauthorizeError(ex) is { } mapped)
        {
            throw new PaymentOperationException(
                $"Authorization {authId} for order {order.Id} is stale and could not be renewed: {mapped.Message} Operator action required: the authorization can no longer be captured; contact the customer to obtain a new payment, or cancel the order.",
                409, "AUTHORIZATION_NOT_RENEWABLE", innerException: mapped);
        }
    }

    private async Task<CapturedPayment> CaptureAsync(Order order, string authorizationId, string currency,
        decimal amount, CancellationToken cancellationToken)
    {
        return await Bounded(ct => _paypal.Payments.CaptureAuthorizedPayment(
            new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = $"eshop-{order.PaymentNonce}-capture",
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = FormatAmount(amount) },
                    FinalCapture = true
                }
            }, cancellationToken: ct), cancellationToken);
    }

    private async Task ApplyAuthorizationAsync(Order order, PaymentClaim claim, string payPalOrderId,
        AuthorizationWithAdditionalData authorization, string? fallbackStatus, string currency,
        decimal fallbackAmount, CancellationToken cancellationToken)
    {
        var authStatus = authorization.Status?.ToString() ?? fallbackStatus;
        var expiresAt = ParseDate(authorization.ExpirationTime);
        var authorizedAmount = TryParseAmount(authorization.Amount?.Value, out var parsed)
            ? parsed
            : fallbackAmount;
        var authCurrency = authorization.Amount?.CurrencyCode ?? currency;

        order.MarkAuthorized(payPalOrderId, authorization.Id!, authStatus, expiresAt, authorizedAmount,
            authCurrency);
        claim.Status = "Completed";
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Authorized order {OrderId}: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount} {Currency}, expires {ExpiresAt}",
            order.Id, payPalOrderId, authorization.Id, authorizedAmount, authCurrency, expiresAt);
    }

    private async Task<PayPalOrder> SettleCreateOrderAsync(Order order, string currency, string amountString,
        CancellationToken cancellationToken, Exception original)
    {
        try
        {
            return await Bounded(ct => _paypal.Orders.CreateOrder(
                BuildCreateOrderRequest(order, currency, amountString), cancellationToken: ct),
                cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or PaymentOperationException)
        {
            throw new PaymentOperationException(
                $"PayPal order creation outcome is unknown for order {order.Id}; retry the pay request to settle.",
                504, "PAYPAL_OUTCOME_UNKNOWN", innerException: original);
        }
    }

    private static CreateOrderRequest BuildCreateOrderRequest(Order order, string currency, string amountString)
    {
        return new CreateOrderRequest
        {
            PayPalRequestId = $"eshop-{order.PaymentNonce}-create",
            Prefer = "return=representation",
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new List<PurchaseUnitRequest>
                {
                    new()
                    {
                        
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = amountString },
                        CustomId = OrderReference(order),
                        Description = $"eShop order {order.Id}"
                    }
                }
            }
        };
    }

    private async Task<AuthorizationWithAdditionalData?> TryFindAuthorizationInOrderAsync(string payPalOrderId,
        CancellationToken cancellationToken)
    {
        try
        {
            var payPalOrder = await Bounded(ct => _paypal.Orders.GetOrder(
                new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct), cancellationToken);
            return FindAuthorization(payPalOrder.PurchaseUnits);
        }
        catch (Exception ex) when (ex is SdkException or PaymentOperationException)
        {
            return null;
        }
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(IReadOnlyList<PurchaseUnit>? purchaseUnits)
    {
        return purchaseUnits?
            .SelectMany(pu => pu.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .FirstOrDefault();
    }

    private async Task<CapturedPayment?> TrySettleCaptureAsync(Order order, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(order.PayPalOrderId))
        {
            return null;
        }

        try
        {
            var payPalOrder = await Bounded(ct => _paypal.Orders.GetOrder(
                new GetOrderRequest { Id = order.PayPalOrderId! }, cancellationToken: ct), cancellationToken);
            var capture = payPalOrder.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Captures ?? Array.Empty<OrdersCapture>())
                .FirstOrDefault();

            if (capture is null || string.IsNullOrEmpty(capture.Id))
            {
                return null;
            }

            return new CapturedPayment
            {
                Id = capture.Id,
                Status = capture.Status,
                Amount = capture.Amount,
                InvoiceId = capture.InvoiceId,
                CustomId = capture.CustomId,
                FinalCapture = capture.FinalCapture,
                SellerReceivableBreakdown = capture.SellerReceivableBreakdown,
                CreateTime = capture.CreateTime,
                UpdateTime = capture.UpdateTime
            };
        }
        catch (Exception ex) when (ex is SdkException or PaymentOperationException)
        {
            return null;
        }
    }

    private async Task<PaymentAuthorization?> TryGetAuthorizationAsync(string authorizationId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Bounded(ct => _paypal.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
                cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or PaymentOperationException)
        {
            return null;
        }
    }

    private async Task<(IReadOnlyList<TransactionInformation> Transactions, int PagesFetched, int? TotalPages,
        bool Truncated)> FetchPayPalTransactionsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var all = new List<TransactionInformation>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pagesFetched = 0;
        int? totalPages = null;
        var truncated = false;

        var chunkStart = from;
        while (chunkStart < to && !truncated)
        {
            var chunkEnd = chunkStart.AddDays(30);
            if (chunkEnd > to)
            {
                chunkEnd = to;
            }

            var page = 1;
            while (true)
            {
                if (pagesFetched >= MaxReconciliationPages)
                {
                    truncated = true;
                    break;
                }

                SearchResponse response;
                try
                {
                    response = await Bounded(ct => _paypal.TransactionSearch.SearchTransactions(
                        new SearchTransactionsRequest
                        {
                            StartDate = FormatSearchDate(chunkStart),
                            EndDate = FormatSearchDate(chunkEnd),
                            Fields = "transaction_info",
                            BalanceAffectingRecordsOnly = "N",
                            PageSize = ReconciliationPageSize,
                            Page = page
                        }, cancellationToken: ct), cancellationToken);
                }
                catch (SdkTimeoutException ex)
                {
                    throw new PaymentOperationException("PayPal transaction search timed out.", 504,
                        "PAYPAL_TIMEOUT", innerException: ex);
                }
                catch (SdkConnectionException ex)
                {
                    throw new PaymentOperationException("Could not reach PayPal for transaction search.", 502,
                        "PAYPAL_CONNECTION", innerException: ex);
                }
                catch (ResponseDeserializationException ex)
                {
                    throw MapDeserialization("search transactions", ex);
                }
                catch (AuthSchemeException ex)
                {
                    throw MapAuth(ex);
                }
                catch (ApiException<RawError> ex)
                {
                    if (ex.StatusCode == HttpStatusCode.NotFound && IsReportingDataUnavailable(ex.Error))
                    {
                        break;
                    }

                    throw MapRaw("search transactions", ex.StatusCode, ex.Error, ex);
                }

                pagesFetched++;
                if (response.TotalPages.HasValue)
                {
                    totalPages = (totalPages ?? 0) + response.TotalPages.Value;
                }

                var details = response.TransactionDetails;
                if (details is null || details.Count == 0)
                {
                    break;
                }

                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }

                    var key = $"{info.TransactionId}|{info.TransactionEventCode}|{info.TransactionInitiationDate}|{info.TransactionAmount?.Value}|{info.TransactionStatus}";
                    if (seen.Add(key))
                    {
                        all.Add(info);
                    }
                }

                if (response.TotalPages.HasValue)
                {
                    if (page >= response.TotalPages.Value)
                    {
                        break;
                    }
                }
                else if (details.Count < ReconciliationPageSize)
                {
                    break;
                }

                page++;
            }

            chunkStart = chunkEnd;
        }

        return (all, pagesFetched, totalPages, truncated);
    }

    private static bool IsReportingDataUnavailable(RawError? error)
    {
        try
        {
            var body = error?.ReadAsString() ?? string.Empty;
            return body.Contains("not available", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string OrderReference(Order order) => $"eshop-order-{order.Id}-{order.PaymentNonce[..8]}";

    private static bool TransactionMatchesOrder(TransactionInformation info, Order order,
        IReadOnlyCollection<RefundRecord> refunds)
    {
        var orderRef = OrderReference(order);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(order.PayPalOrderId)) ids.Add(order.PayPalOrderId!);
        if (!string.IsNullOrEmpty(order.AuthorizationId)) ids.Add(order.AuthorizationId!);
        if (!string.IsNullOrEmpty(order.CaptureId)) ids.Add(order.CaptureId!);
        foreach (var refund in refunds.Where(r => r.OrderId == order.Id))
        {
            if (!string.IsNullOrEmpty(refund.PayPalRefundId)) ids.Add(refund.PayPalRefundId!);
        }

        if (!string.IsNullOrEmpty(info.TransactionId) && ids.Contains(info.TransactionId!))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(info.PaypalReferenceId) && ids.Contains(info.PaypalReferenceId!))
        {
            return true;
        }

        if (string.Equals(info.InvoiceId, orderRef, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(info.CustomField, orderRef, StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<IReadOnlyList<RefundRecord>> LoadRefundsAsync(int orderId,
        CancellationToken cancellationToken)
    {
        return await _db.RefundRecords
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    private async Task<(bool acquired, PaymentClaim? claim)> TryAcquireClaimAsync(string key, string operation,
        int orderId, string payPalRequestId, CancellationToken cancellationToken)
    {
        var existing = await _db.PaymentClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (existing is not null)
        {
            return (false, existing);
        }

        var claim = new PaymentClaim
        {
            Key = key,
            Operation = operation,
            OrderId = orderId,
            Status = "Pending",
            PayPalRequestId = payPalRequestId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _db.PaymentClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return (true, claim);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            existing = await _db.PaymentClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key,
                cancellationToken);
            if (existing is not null)
            {
                return (false, existing);
            }

            throw;
        }
    }

    private async Task ReleaseClaimAsync(PaymentClaim claim, CancellationToken cancellationToken)
    {
        var tracked = await _db.PaymentClaims.FirstOrDefaultAsync(c => c.Key == claim.Key, cancellationToken);
        if (tracked is not null)
        {
            _db.PaymentClaims.Remove(tracked);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task MarkClaimUnknownAsync(PaymentClaim claim, CancellationToken cancellationToken)
    {
        var tracked = await _db.PaymentClaims.FirstOrDefaultAsync(c => c.Key == claim.Key, cancellationToken);
        if (tracked is not null)
        {
            tracked.Status = "Unknown";
            tracked.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task BoundedVoid(Func<CancellationToken, Task> call, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TotalCallBudget);
        try
        {
            await call(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException("PayPal request timed out.", 504, "PAYPAL_TIMEOUT");
        }
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TotalCallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException("PayPal request timed out.", 504, "PAYPAL_TIMEOUT");
        }
    }

    private static SemaphoreSlim LockFor(int orderId) =>
        OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));

    private static string FormatAmount(decimal amount) =>
        amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatSearchDate(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static bool TryParseAmount(string? value, out decimal amount) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out amount);

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string BuildPayPalRefundRequestId(string captureId, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{captureId}:{idempotencyKey}"));
        return $"eshop-refund-{Convert.ToHexString(hash).ToLowerInvariant()[..48]}";
    }

    private static string Last4(string number) =>
        number.Length <= 4 ? number : number[^4..];

    private static (string Number, string Expiry, string SecurityCode, string Name) NormalizeCard(
        CardInput? nested, CardInput? flat)
    {
        var source = nested ?? flat ?? new CardInput();
        var fallback = nested is null ? null : flat;

        var rawNumber = source.Number ?? source.CardNumber ?? fallback?.Number ?? fallback?.CardNumber;
        var number = new string((rawNumber ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19)
        {
            throw new PaymentOperationException("A valid card number is required.", 400, "INVALID_CARD");
        }

        var rawExpiry = source.Expiry ?? fallback?.Expiry;
        var expiry = NormalizeExpiry(rawExpiry);

        var rawSecurityCode = source.SecurityCode ?? source.Cvv ?? fallback?.SecurityCode ?? fallback?.Cvv;
        var securityCode = new string((rawSecurityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (securityCode.Length is < 3 or > 4)
        {
            throw new PaymentOperationException("A valid card security code is required.", 400, "INVALID_CARD");
        }

        var name = source.Name ?? source.CardholderName ?? fallback?.Name ?? fallback?.CardholderName;
        name = string.IsNullOrWhiteSpace(name) ? "eShop Shopper" : name!.Trim();

        return (number, expiry, securityCode, name);
    }

    private static string NormalizeExpiry(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            throw new PaymentOperationException("Card expiry is required (YYYY-MM or MM/YY).", 400,
                "INVALID_CARD_EXPIRY");
        }

        string? yearPart = null;
        string? monthPart = null;

        if (value.Length == 7 && value[4] == '-' && value.Take(4).All(char.IsDigit) &&
            value.Skip(5).All(char.IsDigit))
        {
            yearPart = value[..4];
            monthPart = value[5..];
        }
        else
        {
            var parts = value.Split(['/', '-'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0].All(char.IsDigit) && parts[1].All(char.IsDigit))
            {
                monthPart = parts[0].PadLeft(2, '0');
                yearPart = parts[1].Length == 2 ? $"20{parts[1]}" : parts[1];
            }
        }

        if (!int.TryParse(monthPart, out var month) || month is < 1 or > 12 ||
            !int.TryParse(yearPart, out var year) || yearPart!.Length != 4)
        {
            throw new PaymentOperationException("Card expiry must be in YYYY-MM or MM/YY format.", 400,
                "INVALID_CARD_EXPIRY");
        }

        return $"{year:D4}-{month:D2}";
    }

    private static PayPalAddress BuildPayPalAddress(BillingAddressInput? input, Address? shipTo)
    {
        var country = input?.CountryCode ?? input?.Country;
        var countryCode = NormalizeCountryCode(country);
        return new PayPalAddress
        {
            AddressLine1 = FirstNonEmpty(input?.AddressLine1, shipTo?.Street, "123 Main St."),
            AddressLine2 = string.IsNullOrWhiteSpace(input?.AddressLine2) ? null : input!.AddressLine2,
            AdminArea2 = FirstNonEmpty(input?.City, shipTo?.City, "Kent"),
            AdminArea1 = FirstNonEmpty(input?.State, shipTo?.State, "OH"),
            PostalCode = FirstNonEmpty(input?.PostalCode, shipTo?.ZipCode, "44240"),
            CountryCode = countryCode
        };
    }

    private static string NormalizeCountryCode(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return "US";
        }

        var value = country.Trim();
        if (value.Length == 2)
        {
            return value.ToUpperInvariant();
        }

        if (value.Equals("United States", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("USA", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("United States of America", StringComparison.OrdinalIgnoreCase))
        {
            return "US";
        }

        return "US";
    }

    private static string FirstNonEmpty(string? first, string? second, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(first)) return first!;
        if (!string.IsNullOrWhiteSpace(second)) return second!;
        return fallback;
    }

    private static OrderDto ToOrderDto(Order order, IEnumerable<RefundRecord> refunds)
    {
        var refundList = refunds.ToList();
        var captured = order.CapturedAmount ?? 0m;
        return new OrderDto
        {
            OrderId = order.Id,
            PaymentState = order.PaymentState.ToString(),
            Currency = order.Currency,
            Total = order.Total(),
            OrderDate = order.OrderDate,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAmount = order.AuthorizedAmount,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundable = Math.Max(0m, captured - order.RefundedAmount),
            AuthorizedAt = order.AuthorizedAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList(),
            Refunds = refundList.Select(r => ToRefundDto(order, r)).ToList()
        };
    }

    private static RefundDto ToRefundDto(Order order, RefundRecord record)
    {
        var captured = order.CapturedAmount ?? 0m;
        return new RefundDto
        {
            RefundId = record.PayPalRefundId ?? record.ClaimKey,
            OrderId = order.Id,
            Amount = record.Amount,
            Currency = record.Currency,
            Status = record.Status,
            TotalRefunded = order.RefundedAmount,
            RemainingRefundable = Math.Max(0m, captured - order.RefundedAmount),
            PaymentState = order.PaymentState.ToString(),
            CreatedAt = record.CreatedAt
        };
    }

    private static PaymentMethodDto ToPaymentMethodDto(PaymentMethod method)
    {
        return new PaymentMethodDto
        {
            PaymentMethodId = method.Id,
            Last4 = method.Last4,
            Brand = method.Brand,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    private static bool IsLikelyStaleCaptureError(Exception ex)
    {
        if (ex is not ApiException<CaptureAuthorizedPaymentError> captureError)
        {
            return false;
        }

        if (captureError.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            return true;
        }

        if (captureError.Error.TryGetError(out var error))
        {
            var text = string.Join(" ",
                new[] { error.Name, error.Message }.Concat(error.Details?.Select(d => d.Issue) ??
                                                            Enumerable.Empty<string>()));
            return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("STALE", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("AUTHORIZATION", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private PaymentOperationException MapCreateOrderError(Exception ex)
    {
        if (ex is ApiException<CreateOrderError> e)
        {
            if (e.Error.TryGetError(out var error)) return MapError("create order", e.StatusCode, error, e);
            if (e.Error.TryGetRawError(out var raw)) return MapRaw("create order", e.StatusCode, raw, e);
            return MapRaw("create order", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapAuthorizeOrderError(Exception ex)
    {
        if (ex is ApiException<AuthorizeOrderError> e)
        {
            if (e.Error.TryGetError(out var error)) return MapError("authorize payment", e.StatusCode, error, e);
            if (e.Error.TryGetRawError(out var raw)) return MapRaw("authorize payment", e.StatusCode, raw, e);
            return MapRaw("authorize payment", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapGetAuthorizedError(Exception ex)
    {
        if (ex is ApiException<GetAuthorizedPaymentError> e)
        {
            if (e.Error.TryGetError(out var error)) return MapError("get authorization", e.StatusCode, error, e);
            if (e.Error.TryGetNoContent(out var raw)) return MapRaw("get authorization", e.StatusCode, raw, e);
            if (e.Error.TryGetRawError(out var raw2)) return MapRaw("get authorization", e.StatusCode, raw2, e);
            return MapRaw("get authorization", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapReauthorizeError(Exception ex)
    {
        if (ex is ApiException<ReauthorizePaymentError> e)
        {
            if (e.Error.TryGetError(out var error)) return MapError("reauthorize payment", e.StatusCode, error, e);
            if (e.Error.TryGetNoContent(out var raw)) return MapRaw("reauthorize payment", e.StatusCode, raw, e);
            if (e.Error.TryGetRawError(out var raw2)) return MapRaw("reauthorize payment", e.StatusCode, raw2, e);
            return MapRaw("reauthorize payment", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapCaptureError(Exception ex)
    {
        if (ex is ApiException<CaptureAuthorizedPaymentError> e)
        {
            if (e.Error.TryGetError(out var error)) return MapError("capture payment", e.StatusCode, error, e);
            if (e.Error.TryGetNoContent(out var raw)) return MapRaw("capture payment", e.StatusCode, raw, e);
            if (e.Error.TryGetRawError(out var raw2)) return MapRaw("capture payment", e.StatusCode, raw2, e);
            return MapRaw("capture payment", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapVoidError(Exception ex)
    {
        if (ex is ApiException<VoidPaymentError> e)
        {
            if (e.Error.TryGetError(out var error)) return MapError("void payment", e.StatusCode, error, e);
            if (e.Error.TryGetNoContent(out var raw)) return MapRaw("void payment", e.StatusCode, raw, e);
            if (e.Error.TryGetRawError(out var raw2)) return MapRaw("void payment", e.StatusCode, raw2, e);
            return MapRaw("void payment", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapRefundError(Exception ex)
    {
        if (ex is ApiException<RefundCapturedPaymentError> e)
        {
            if (e.Error.TryGetError(out var error)) return MapError("refund payment", e.StatusCode, error, e);
            if (e.Error.TryGetNoContent(out var raw)) return MapRaw("refund payment", e.StatusCode, raw, e);
            if (e.Error.TryGetRawError(out var raw2)) return MapRaw("refund payment", e.StatusCode, raw2, e);
            return MapRaw("refund payment", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapCreateTokenError(Exception ex)
    {
        if (ex is ApiException<CreatePaymentTokenError> e)
        {
            if (e.Error.TryGetErrorPaymentMethodTokens(out var error))
            {
                return MapVaultError("create payment token", e.StatusCode, error, e);
            }

            if (e.Error.TryGetRawError(out var raw)) return MapRaw("create payment token", e.StatusCode, raw, e);
            return MapRaw("create payment token", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapDeleteTokenError(Exception ex)
    {
        if (ex is ApiException<DeletePaymentTokenError> e)
        {
            if (e.Error.TryGetErrorPaymentMethodTokens(out var error))
            {
                return MapVaultError("delete payment token", e.StatusCode, error, e);
            }

            if (e.Error.TryGetRawError(out var raw)) return MapRaw("delete payment token", e.StatusCode, raw, e);
            return MapRaw("delete payment token", e.StatusCode, null, e);
        }

        return null!;
    }

    private PaymentOperationException MapError(string operation, HttpStatusCode status, PayPalError error,
        Exception inner)
    {
        var issues = error.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).ToArray();
        var issueText = issues is { Length: > 0 } ? $" ({string.Join(", ", issues)})" : string.Empty;
        _logger.LogWarning(
            "PayPal {Operation} failed: HTTP {StatusCode}, name={Name}, issues={Issues}, debug_id={DebugId}",
            operation, (int)status, error.Name, issueText, error.DebugId);
        return new PaymentOperationException(
            $"PayPal {operation} failed [{error.Name}{issueText}]: {error.Message} (debug_id: {error.DebugId})",
            MapStatus(status), "PAYPAL_ERROR", innerException: inner);
    }

    private PaymentOperationException MapVaultError(string operation, HttpStatusCode status,
        ErrorPaymentMethodTokens error, Exception inner)
    {
        var issues = error.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).ToArray();
        var issueText = issues is { Length: > 0 } ? $" ({string.Join(", ", issues)})" : string.Empty;
        _logger.LogWarning(
            "PayPal {Operation} failed: HTTP {StatusCode}, name={Name}, issues={Issues}, debug_id={DebugId}",
            operation, (int)status, error.Name, issueText, error.DebugId);
        return new PaymentOperationException(
            $"PayPal {operation} failed [{error.Name}{issueText}]: {error.Message} (debug_id: {error.DebugId})",
            MapStatus(status), "PAYPAL_ERROR", innerException: inner);
    }

    private PaymentOperationException MapRaw(string operation, HttpStatusCode status, RawError? raw, Exception inner)
    {
        var body = string.Empty;
        try
        {
            body = raw?.ReadAsString() ?? string.Empty;
        }
        catch
        {
            // Ignore unreadable raw bodies; never leak SDK internals.
        }

        if (body.Length > 300)
        {
            body = body[..300];
        }

        _logger.LogWarning("PayPal {Operation} failed: HTTP {StatusCode}, body={Body}",
            operation, (int)status, body);
        var message = string.IsNullOrWhiteSpace(body)
            ? $"PayPal {operation} failed with HTTP {(int)status}."
            : $"PayPal {operation} failed with HTTP {(int)status}: {body}";
        return new PaymentOperationException(message, MapStatus(status), "PAYPAL_ERROR", innerException: inner);
    }

    private static int MapStatus(HttpStatusCode status)
    {
        var code = (int)status;
        if (code is 401 or 403) return 502;
        if (code == 429) return 503;
        if (code >= 500) return 502;
        if (code == 404) return 404;
        if (code == 409) return 409;
        if (code == 422) return 422;
        if (code == 400) return 400;
        return 502;
    }

    private static PaymentOperationException MapDeserialization(string operation,
        ResponseDeserializationException ex)
    {
        var statusCode = (int)ex.StatusCode is >= 200 and < 300 ? 502 : (int)ex.StatusCode;
        return new PaymentOperationException(
            $"PayPal {operation} returned a response that could not be processed.", statusCode,
            "PAYPAL_INVALID_RESPONSE", innerException: ex);
    }

    private static PaymentOperationException MapAuth(AuthSchemeException ex)
    {
        return new PaymentOperationException(
            "PayPal authentication failed; check PayPal:ClientId and PayPal:ClientSecret.", 502,
            "PAYPAL_AUTH", innerException: ex);
    }

    private PaymentOperationException MapUnexpected(string operation, Exception ex)
    {
        _logger.LogError(ex, "Unexpected error during PayPal {Operation}", operation);
        return new PaymentOperationException($"Unexpected error during {operation}.", 500, "INTERNAL_ERROR",
            innerException: ex);
    }
}
