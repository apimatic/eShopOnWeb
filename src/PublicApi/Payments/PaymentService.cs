using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Errors;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using EshopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using PayPalAddress = PayPalServerSdk.Models.Address;
using PayPalCreateOrderRequest = PayPalServerSdk.Requests.Orders.CreateOrderRequest;
using PayPalOrderModel = PayPalServerSdk.Models.Order;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface IPaymentService
{
    Task<CreateOrderResponse> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken);
    Task<PaymentResultResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken);
    Task<PaymentResultResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<PaymentResultResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<RefundResponse> RefundOrderAsync(string? buyerId, int orderId, RefundOrderRequest request, string? idempotencyKeyHeader, CancellationToken cancellationToken);
    Task<List<MyOrderResponse>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);
}

public sealed class PaymentService : IPaymentService
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PaymentService> logger)
    {
        _db = db;
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<CreateOrderResponse> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new AppValidationException("A signed-in shopper identity is required.");
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            throw new AppValidationException("At least one catalog item is required to place an order.");
        }

        var requested = request.Items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new { CatalogItemId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .ToList();

        if (requested.Any(i => i.CatalogItemId <= 0 || i.Quantity <= 0))
        {
            throw new AppValidationException("Each order item must have a positive catalogItemId and quantity.");
        }

        var ids = requested.Select(i => i.CatalogItemId).ToArray();
        var catalogItems = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken);
        if (catalogItems.Count != ids.Length)
        {
            var missing = ids.Except(catalogItems.Select(c => c.Id));
            throw new AppValidationException($"Unknown catalog item id(s): {string.Join(", ", missing)}.");
        }

        var orderItems = requested.Select(line =>
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var picture = string.IsNullOrWhiteSpace(catalogItem.PictureUri) ? "e-catalog-item-default.png" : catalogItem.PictureUri;
            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, picture);
            return new OrderItem(ordered, catalogItem.Price, line.Quantity);
        }).ToList();

        var shipping = CardInputNormalizer.NormalizeBilling(request.ShippingAddress);
        var address = new EshopAddress(
            shipping.AddressLine1 ?? "1 Main St",
            shipping.AdminArea2 ?? "San Jose",
            shipping.AdminArea1 ?? "CA",
            shipping.CountryCode ?? "US",
            shipping.PostalCode ?? "95131");

        var order = new EshopOrder(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        var payment = new PaymentRecord(order.Id, buyerId, _settings.Currency.ToUpperInvariant());
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created eShop order {OrderId} for buyer {BuyerId} total {Total} {Currency}",
            order.Id, buyerId, order.Total(), _settings.Currency);

        return new CreateOrderResponse
        {
            OrderId = order.Id,
            Status = order.PaymentState.ToString(),
            PaymentState = order.PaymentState.ToString(),
            Total = order.Total(),
            Currency = _settings.Currency.ToUpperInvariant(),
            OrderDate = order.OrderDate
        };
    }

    public async Task<PaymentResultResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, buyerId, cancellationToken);
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment is null)
            {
                payment = new PaymentRecord(orderId, buyerId, _settings.Currency.ToUpperInvariant());
                _db.Payments.Add(payment);
                await _db.SaveChangesAsync(cancellationToken);
            }

            if (order.PaymentState == PaymentState.Cancelled || order.FulfilmentState == FulfilmentState.Cancelled)
            {
                throw new AppConflictException("This order's payment was cancelled and cannot be authorized again.");
            }

            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                return BuildResult(order, payment, false);
            }

            var claimKey = $"pay:{orderId}";
            var claim = await TryClaimAsync(claimKey, "pay", orderId, cancellationToken);
            if (claim is null)
            {
                await _db.Entry(payment).ReloadAsync(cancellationToken);
                await _db.Entry(order).ReloadAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(payment.AuthorizationId))
                {
                    return BuildResult(order, payment, false);
                }
                throw new AppConflictException("A payment for this order is already in progress or has an unknown outcome.", "payment_in_progress");
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? _settings.Currency.ToUpperInvariant() : payment.Currency;
            var total = order.Total();
            if (total <= 0)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw new AppValidationException("Order total must be greater than zero.");
            }

            CardRequest cardRequest;
            var paymentMethodId = request.PaymentMethodId ?? request.SavedCardId;
            if (paymentMethodId.HasValue)
            {
                var saved = await _db.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == paymentMethodId.Value && m.BuyerId == buyerId, cancellationToken);
                if (saved is null)
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new AppNotFoundException("Saved payment method was not found.");
                }

                cardRequest = new CardRequest
                {
                    VaultId = saved.PayPalPaymentTokenId,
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
                NormalizedCard normalized;
                try
                {
                    normalized = CardInputNormalizer.Normalize(request.Card, request.GetFlatCard());
                }
                catch
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw;
                }

                cardRequest = new CardRequest
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = new PayPalAddress
                    {
                        AddressLine1 = normalized.BillingAddress.AddressLine1,
                        AddressLine2 = normalized.BillingAddress.AddressLine2,
                        AdminArea2 = normalized.BillingAddress.AdminArea2,
                        AdminArea1 = normalized.BillingAddress.AdminArea1,
                        PostalCode = normalized.BillingAddress.PostalCode,
                        CountryCode = normalized.BillingAddress.CountryCode
                    }
                };
            }

            PayPalOrderModel createdOrder;
            try
            {
                if (!string.IsNullOrWhiteSpace(payment.PayPalOrderId))
                {
                    createdOrder = await _client.Orders.GetOrder(
                        new GetOrderRequest { Id = payment.PayPalOrderId }, NoRetry, cancellationToken);
                }
                else
                {
                    createdOrder = await CreatePayPalOrderWithSettlementAsync(order, payment, currency, total, cardRequest, claim, cancellationToken);
                }
            }
            catch (AppException)
            {
                throw;
            }
            catch (ApiException<CreateOrderError> ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                if (ex.Error.TryGetError(out var error))
                {
                    throw PayPalErrorMapper.FromError("CreateOrder", error, (int)ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw PayPalErrorMapper.FromRaw("CreateOrder", raw);
                }
                throw PayPalErrorMapper.FromTransport("CreateOrder", ex);
            }
            catch (ApiException<GetOrderError> ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                if (ex.Error.TryGetError(out var error))
                {
                    throw PayPalErrorMapper.FromError("GetOrder", error, (int)ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw PayPalErrorMapper.FromRaw("GetOrder", raw);
                }
                throw PayPalErrorMapper.FromTransport("GetOrder", ex);
            }
            catch (SdkException ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw PayPalErrorMapper.FromTransport("CreateOrder", ex);
            }

            var payPalOrderId = createdOrder.Id ?? payment.PayPalOrderId ?? string.Empty;
            var authorization = ExtractAuthorization(createdOrder.PurchaseUnits);
            if (IsPayerActionRequired(createdOrder.Status, createdOrder.Links) || authorization.Id is null)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                if (IsPayerActionRequired(createdOrder.Status, createdOrder.Links))
                {
                    throw new AppConflictException("PayPal requires shopper approval in a browser before this card payment can be authorized.", "payer_action_required");
                }
                throw new AppProviderException("PayPal did not return an authorization for the card payment.", "missing_authorization_id", 502);
            }

            payment.SetAuthorization(authorization.Id, authorization.Status, authorization.ExpiresAt);
            order.MarkAuthorized();
            claim.Complete();
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Authorized order {OrderId} with PayPal order {PayPalOrderId}, authorization {AuthorizationId}",
                orderId, payPalOrderId, authorization.Id);
            return BuildResult(order, payment, false);
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<PayPalOrderModel> CreatePayPalOrderWithSettlementAsync(
        EshopOrder order,
        PaymentRecord payment,
        string currency,
        decimal total,
        CardRequest cardRequest,
        PaymentOperationClaim claim,
        CancellationToken ct)
    {
        var body = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PaymentSource = new PaymentSource { Card = cardRequest },
            PurchaseUnits = new List<PurchaseUnitRequest>
            {
                new()
                {
                    Amount = new AmountWithBreakdown
                    {
                        CurrencyCode = currency,
                        Value = MoneyFormatting.Format(total, currency)
                    },
                    InvoiceId = payment.InvoiceId,
                    CustomId = payment.InvoiceId,
                    Description = $"eShop order {order.Id}"
                }
            }
        };
        var requestId = DeterministicRequestId($"esw-{payment.InvoiceId}-create");
        var request = new PayPalCreateOrderRequest
        {
            Body = body,
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        try
        {
            var created = await _client.Orders.CreateOrder(request, NoRetry, ct);
            if (string.IsNullOrWhiteSpace(created.Id))
            {
                await ReleaseClaimAsync(claim, ct);
                throw new AppProviderException("CreateOrder succeeded but PayPal did not return an order id.", "missing_order_id", 502);
            }

            payment.SetPayPalOrder(created.Id);
            await _db.SaveChangesAsync(ct);
            return created;
        }
        catch (ApiException<CreateOrderError>)
        {
            throw;
        }
        catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
        {
            try
            {
                var retried = await _client.Orders.CreateOrder(request, NoRetry, ct);
                if (!string.IsNullOrWhiteSpace(retried.Id))
                {
                    payment.SetPayPalOrder(retried.Id);
                    await _db.SaveChangesAsync(ct);
                    return retried;
                }
            }
            catch (Exception retryEx) when (retryEx is SdkException or ApiException<CreateOrderError>)
            {
                if (retryEx is ApiException<CreateOrderError>) throw;
            }

            claim.MarkUnknown("CreateOrder outcome unknown");
            await _db.SaveChangesAsync(ct);
            throw new AppUnknownOutcomeException("CreateOrder outcome is unknown after a transport failure; the payment was not authorized.");
        }
    }

    private async Task<OrderAuthorizeResponse> AuthorizeWithSettlementAsync(
        EshopOrder order,
        PaymentRecord payment,
        string payPalOrderId,
        CardRequest cardRequest,
        PaymentOperationClaim claim,
        CancellationToken ct)
    {
        var request = new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
            },
            PayPalRequestId = DeterministicRequestId($"esw-{payment.InvoiceId}-authorize"),
            Prefer = "return=representation"
        };

        try
        {
            return await _client.Orders.AuthorizeOrder(request, NoRetry, ct);
        }
        catch (ApiException<AuthorizeOrderError>)
        {
            throw;
        }
        catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
        {
            var settled = await TrySettleAuthorizationFromOrderAsync(order, payment, payPalOrderId, claim, ct);
            if (settled is not null)
            {
                return await RebuildAuthorizeResponseAsync(payPalOrderId, ct);
            }

            try
            {
                return await _client.Orders.AuthorizeOrder(request, NoRetry, ct);
            }
            catch (ApiException<AuthorizeOrderError>)
            {
                throw;
            }
            catch (Exception retryEx) when (retryEx is SdkException)
            {
                claim.MarkUnknown("AuthorizeOrder outcome unknown");
                await _db.SaveChangesAsync(ct);
                throw new AppUnknownOutcomeException("AuthorizeOrder outcome is unknown after a transport failure; check the order state before retrying.");
            }
        }
    }

    private async Task<OrderAuthorizeResponse> RebuildAuthorizeResponseAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, NoRetry, ct);
        return new OrderAuthorizeResponse
        {
            Id = order.Id,
            Status = order.Status,
            PurchaseUnits = order.PurchaseUnits,
            Links = order.Links
        };
    }

    private async Task<PaymentResultResponse?> TrySettleAuthorizationFromOrderAsync(
        EshopOrder order,
        PaymentRecord payment,
        string payPalOrderId,
        PaymentOperationClaim claim,
        CancellationToken ct)
    {
        try
        {
            var payPalOrder = await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, NoRetry, ct);
            var authorization = ExtractAuthorization(payPalOrder.PurchaseUnits);
            if (authorization.Id is null) return null;

            payment.SetAuthorization(authorization.Id, authorization.Status, authorization.ExpiresAt);
            order.MarkAuthorized();
            claim.Complete();
            await _db.SaveChangesAsync(ct);
            return BuildResult(order, payment, false);
        }
        catch (ApiException<GetOrderError>)
        {
            return null;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    public async Task<PaymentResultResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, null, cancellationToken);
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new AppConflictException("Order has no authorized payment to capture.");
            }

            if (order.FulfilmentState == FulfilmentState.Cancelled || payment.Status == "Cancelled")
            {
                throw new AppConflictException("A cancelled order cannot be fulfilled.");
            }

            if (order.FulfilmentState == FulfilmentState.Fulfilled && !string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                return BuildResult(order, payment, false);
            }

            if (!string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                order.MarkCaptured();
                await _db.SaveChangesAsync(cancellationToken);
                return BuildResult(order, payment, false);
            }

            var claim = await TryClaimAsync($"fulfil:{orderId}", "fulfil", orderId, cancellationToken);
            if (claim is null)
            {
                await _db.Entry(payment).ReloadAsync(cancellationToken);
                await _db.Entry(order).ReloadAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(payment.CaptureId))
                {
                    return BuildResult(order, payment, false);
                }
                throw new AppConflictException("Fulfilment for this order is already in progress or has an unknown outcome.", "fulfilment_in_progress");
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? _settings.Currency.ToUpperInvariant() : payment.Currency;
            var total = order.Total();
            var authorizationId = payment.AuthorizationId!;
            var reauthorized = false;

            try
            {
                var authState = await GetAuthorizationStateAsync(authorizationId, cancellationToken);
                if (authState.Status is "VOIDED" or "DENIED")
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new AppConflictException($"Authorization {authorizationId} for order {orderId} is {authState.Status} and cannot be captured. The shopper must authorize a new payment.");
                }

                if (authState.ExpiresAt.HasValue && authState.ExpiresAt.Value <= DateTimeOffset.UtcNow.AddMinutes(1))
                {
                    var renewed = await ReauthorizeAsync(order, payment, authorizationId, currency, total, cancellationToken);
                    authorizationId = renewed.AuthorizationId;
                    reauthorized = true;
                    await _db.SaveChangesAsync(cancellationToken);
                }

                CapturedPayment captured;
                try
                {
                    captured = await CaptureAuthorizationAsync(order, payment, authorizationId, currency, total, cancellationToken);
                }
                catch (ApiException<CaptureAuthorizedPaymentError> ex) when ((int)ex.StatusCode == 422 && !reauthorized)
                {
                    var renewed = await ReauthorizeAsync(order, payment, authorizationId, currency, total, cancellationToken);
                    authorizationId = renewed.AuthorizationId;
                    reauthorized = true;
                    await _db.SaveChangesAsync(cancellationToken);
                    captured = await CaptureAuthorizationAsync(order, payment, authorizationId, currency, total, cancellationToken);
                }
                catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
                {
                    var settled = await TrySettleCaptureAsync(order, payment, claim, cancellationToken);
                    if (settled is not null)
                    {
                        return settled;
                    }

                    claim.MarkUnknown("CaptureAuthorizedPayment outcome unknown");
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new AppUnknownOutcomeException("Capture outcome is unknown after a transport failure; check the order before retrying.");
                }

                return await SettleCaptureAsync(order, payment, captured, claim, reauthorized, cancellationToken);
            }
            catch (AppUnknownOutcomeException)
            {
                claim.MarkUnknown("Fulfilment outcome unknown");
                await _db.SaveChangesAsync(cancellationToken);
                throw;
            }
            catch (AppException)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw;
            }
            catch (ApiException<GetAuthorizedPaymentError> ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                if (ex.Error.TryGetError(out var error))
                {
                    if ((int)ex.StatusCode == 404)
                    {
                        throw new AppConflictException($"Authorization {authorizationId} for order {orderId} no longer exists at PayPal. The shopper must authorize a new payment.");
                    }
                    throw PayPalErrorMapper.FromError("GetAuthorizedPayment", error, (int)ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw PayPalErrorMapper.FromRaw("GetAuthorizedPayment", raw);
                }
                throw PayPalErrorMapper.FromTransport("GetAuthorizedPayment", ex);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                if (ex.Error.TryGetError(out var error))
                {
                    if ((int)ex.StatusCode == 409)
                    {
                        throw new AppConflictException($"Authorization {authorizationId} for order {orderId} cannot be captured in its current state ({error.Name}: {error.Message}).");
                    }
                    throw PayPalErrorMapper.FromError("CaptureAuthorizedPayment", error, (int)ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw PayPalErrorMapper.FromRaw("CaptureAuthorizedPayment", noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw PayPalErrorMapper.FromRaw("CaptureAuthorizedPayment", raw);
                }
                throw PayPalErrorMapper.FromTransport("CaptureAuthorizedPayment", ex);
            }
            catch (SdkException ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw PayPalErrorMapper.FromTransport("FulfilOrder", ex);
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<(string? Status, DateTimeOffset? ExpiresAt)> GetAuthorizationStateAsync(string authorizationId, CancellationToken ct)
    {
        try
        {
            var auth = await _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, NoRetry, ct);
            DateTimeOffset? expires = null;
            if (!string.IsNullOrWhiteSpace(auth.ExpirationTime) && DateTimeOffset.TryParse(auth.ExpirationTime, out var parsed))
            {
                expires = parsed;
            }
            return (auth.Status?.Value, expires);
        }
        catch (ApiException<GetAuthorizedPaymentError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new AppConflictException($"Authorization {authorizationId} no longer exists at PayPal. The shopper must authorize a new payment.");
        }
        catch (ApiException<GetAuthorizedPaymentError> ex)
        {
            if (ex.Error.TryGetError(out var error))
            {
                throw PayPalErrorMapper.FromError("GetAuthorizedPayment", error, (int)ex.StatusCode);
            }
            if (ex.Error.TryGetNoContent(out var noContent))
            {
                throw PayPalErrorMapper.FromRaw("GetAuthorizedPayment", noContent);
            }
            if (ex.Error.TryGetRawError(out var raw))
            {
                throw PayPalErrorMapper.FromRaw("GetAuthorizedPayment", raw);
            }
            throw PayPalErrorMapper.FromTransport("GetAuthorizedPayment", ex);
        }
        catch (SdkException ex)
        {
            throw PayPalErrorMapper.FromTransport("GetAuthorizedPayment", ex);
        }
    }

    private async Task<(string AuthorizationId, string? Status, DateTimeOffset? ExpiresAt)> ReauthorizeAsync(
        EshopOrder order,
        PaymentRecord payment,
        string authorizationId,
        string currency,
        decimal total,
        CancellationToken ct)
    {
        try
        {
            var response = await _client.Payments.ReauthorizePayment(
                new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    Body = new ReauthorizeRequest
                    {
                        Amount = new Money { CurrencyCode = currency, Value = MoneyFormatting.Format(total, currency) }
                    },
                    PayPalRequestId = DeterministicRequestId($"esw-{payment.InvoiceId}-reauthorize"),
                    Prefer = "return=representation"
                },
                NoRetry,
                ct);
            var newId = string.IsNullOrWhiteSpace(response.Id) ? authorizationId : response.Id!;
            DateTimeOffset? expires = null;
            if (!string.IsNullOrWhiteSpace(response.ExpirationTime) && DateTimeOffset.TryParse(response.ExpirationTime, out var parsed))
            {
                expires = parsed;
            }
            payment.SetAuthorizationRenewed(newId, response.Status?.Value, expires);
            _logger.LogInformation("Reauthorized order {OrderId}: old {OldAuthorizationId}, new {NewAuthorizationId}", order.Id, authorizationId, newId);
            return (newId, response.Status?.Value, expires);
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            if ((int)ex.StatusCode is 400 or 422)
            {
                var detail = ex.Error.TryGetError(out var error) ? $"{error.Name}: {error.Message}" : "PayPal rejected the renewal";
                throw new AppConflictException(
                    $"Authorization {authorizationId} for order {order.Id} has expired and PayPal cannot renew it ({detail}). The shopper must authorize a new payment: cancel this order and have the shopper create and pay a new order.",
                    "authorization_not_renewable");
            }
            if (ex.Error.TryGetError(out var err))
            {
                throw PayPalErrorMapper.FromError("ReauthorizePayment", err, (int)ex.StatusCode);
            }
            if (ex.Error.TryGetNoContent(out var noContent))
            {
                throw PayPalErrorMapper.FromRaw("ReauthorizePayment", noContent);
            }
            if (ex.Error.TryGetRawError(out var raw))
            {
                throw PayPalErrorMapper.FromRaw("ReauthorizePayment", raw);
            }
            throw PayPalErrorMapper.FromTransport("ReauthorizePayment", ex);
        }
        catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
        {
            try
            {
                var state = await GetAuthorizationStateAsync(authorizationId, ct);
                if (state.ExpiresAt.HasValue && state.ExpiresAt.Value > DateTimeOffset.UtcNow)
                {
                    payment.SetAuthorizationRenewed(authorizationId, state.Status, state.ExpiresAt);
                    return (authorizationId, state.Status, state.ExpiresAt);
                }
            }
            catch (AppException)
            {
            }
            throw new AppUnknownOutcomeException("ReauthorizePayment outcome is unknown after a transport failure; check the authorization before retrying.");
        }
        catch (SdkException ex)
        {
            throw PayPalErrorMapper.FromTransport("ReauthorizePayment", ex);
        }
    }

    private async Task<CapturedPayment> CaptureAuthorizationAsync(
        EshopOrder order,
        PaymentRecord payment,
        string authorizationId,
        string currency,
        decimal total,
        CancellationToken ct)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = MoneyFormatting.Format(total, currency) },
                InvoiceId = payment.InvoiceId,
                FinalCapture = true
            },
            PayPalRequestId = DeterministicRequestId($"esw-{payment.InvoiceId}-capture"),
            Prefer = "return=representation"
        };
        return await _client.Payments.CaptureAuthorizedPayment(request, NoRetry, ct);
    }

    private async Task<PaymentResultResponse> SettleCaptureAsync(
        EshopOrder order,
        PaymentRecord payment,
        CapturedPayment captured,
        PaymentOperationClaim claim,
        bool reauthorized,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(captured.Id))
        {
            await ReleaseClaimAsync(claim, ct);
            throw new AppProviderException("CaptureAuthorizedPayment succeeded but PayPal did not return a capture id.", "missing_capture_id", 502);
        }

        if (captured.Status == CaptureStatus.Declined || captured.Status == CaptureStatus.Failed)
        {
            await ReleaseClaimAsync(claim, ct);
            throw new AppProviderException($"PayPal capture {captured.Id} ended with status {captured.Status}.", "capture_failed", 502);
        }

        var capturedAmount = MoneyFormatting.Parse(captured.Amount?.Value);
        if (capturedAmount <= 0)
        {
            capturedAmount = order.Total();
        }
        var breakdown = captured.SellerReceivableBreakdown;
        var fee = MoneyFormatting.Parse(breakdown?.PaypalFee?.Value);
        var net = breakdown?.NetAmount is null ? capturedAmount - fee : MoneyFormatting.Parse(breakdown.NetAmount.Value);

        payment.SetCapture(captured.Id, captured.Status?.Value, capturedAmount, fee, net);
        order.MarkCaptured();
        claim.Complete();
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Captured order {OrderId} with PayPal capture {CaptureId}: gross {Gross}, fee {Fee}, net {Net}",
            order.Id, captured.Id, capturedAmount, fee, net);

        return BuildResult(order, payment, reauthorized);
    }

    private async Task<PaymentResultResponse?> TrySettleCaptureAsync(
        EshopOrder order,
        PaymentRecord payment,
        PaymentOperationClaim claim,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payment.PayPalOrderId)) return null;
        try
        {
            var payPalOrder = await _client.Orders.GetOrder(new GetOrderRequest { Id = payment.PayPalOrderId }, NoRetry, ct);
            var capture = ExtractCapture(payPalOrder.PurchaseUnits);
            if (capture.Id is null) return null;

            var capturedAmount = MoneyFormatting.Parse(capture.Amount?.Value);
            if (capturedAmount <= 0) capturedAmount = order.Total();
            var breakdown = capture.SellerReceivableBreakdown;
            var fee = MoneyFormatting.Parse(breakdown?.PaypalFee?.Value);
            var net = breakdown?.NetAmount is null ? capturedAmount - fee : MoneyFormatting.Parse(breakdown.NetAmount.Value);
            payment.SetCapture(capture.Id, capture.Status, capturedAmount, fee, net);
            order.MarkCaptured();
            claim.Complete();
            await _db.SaveChangesAsync(ct);
            return BuildResult(order, payment, false);
        }
        catch (ApiException<GetOrderError>)
        {
            return null;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    public async Task<PaymentResultResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, null, cancellationToken);
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment is null)
            {
                throw new AppConflictException("Order has no payment to cancel.");
            }

            if (!string.IsNullOrWhiteSpace(payment.CaptureId) || order.FulfilmentState == FulfilmentState.Fulfilled)
            {
                throw new AppConflictException("A fulfilled order cannot be cancelled; use the refunds endpoint instead.");
            }

            if (order.FulfilmentState == FulfilmentState.Cancelled || payment.Status == "Cancelled")
            {
                return BuildResult(order, payment, false);
            }

            if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new AppConflictException("Order has no authorized payment to cancel.");
            }

            var claim = await TryClaimAsync($"cancel:{orderId}", "cancel", orderId, cancellationToken);
            if (claim is null)
            {
                await _db.Entry(payment).ReloadAsync(cancellationToken);
                await _db.Entry(order).ReloadAsync(cancellationToken);
                if (order.FulfilmentState == FulfilmentState.Cancelled || payment.Status == "Cancelled")
                {
                    return BuildResult(order, payment, false);
                }
                throw new AppConflictException("Cancellation for this order is already in progress or has an unknown outcome.", "cancellation_in_progress");
            }

            var authorizationId = payment.AuthorizationId!;
            try
            {
                var response = await _client.Payments.VoidPayment(
                    new VoidPaymentRequest
                    {
                        AuthorizationId = authorizationId,
                        Prefer = "return=representation"
                    },
                    NoRetry,
                    cancellationToken);

                payment.SetVoided(response.Status?.Value ?? "VOIDED");
                order.MarkCancelled();
                claim.Complete();
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Voided authorization {AuthorizationId} for order {OrderId}", authorizationId, orderId);
                return BuildResult(order, payment, false);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                if ((int)ex.StatusCode is 409 or 422)
                {
                    var state = await TryGetAuthorizationStateAsync(authorizationId, cancellationToken);
                    if (state.Status == "VOIDED")
                    {
                        payment.SetVoided("VOIDED");
                        order.MarkCancelled();
                        claim.Complete();
                        await _db.SaveChangesAsync(cancellationToken);
                        return BuildResult(order, payment, false);
                    }
                    if (state.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                    {
                        await ReleaseClaimAsync(claim, cancellationToken);
                        throw new AppConflictException($"Authorization {authorizationId} has already been captured and cannot be voided; use the refunds endpoint instead.");
                    }
                }

                await ReleaseClaimAsync(claim, cancellationToken);
                if (ex.Error.TryGetError(out var error))
                {
                    throw PayPalErrorMapper.FromError("VoidPayment", error, (int)ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw PayPalErrorMapper.FromRaw("VoidPayment", noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw PayPalErrorMapper.FromRaw("VoidPayment", raw);
                }
                throw PayPalErrorMapper.FromTransport("VoidPayment", ex);
            }
            catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
            {
                var state = await TryGetAuthorizationStateAsync(authorizationId, cancellationToken);
                if (state.Status == "VOIDED")
                {
                    payment.SetVoided("VOIDED");
                    order.MarkCancelled();
                    claim.Complete();
                    await _db.SaveChangesAsync(cancellationToken);
                    return BuildResult(order, payment, false);
                }
                claim.MarkUnknown("VoidPayment outcome unknown");
                await _db.SaveChangesAsync(cancellationToken);
                throw new AppUnknownOutcomeException("VoidPayment outcome is unknown after a transport failure; check the order before retrying.");
            }
            catch (SdkException ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw PayPalErrorMapper.FromTransport("VoidPayment", ex);
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<(string? Status, DateTimeOffset? ExpiresAt)> TryGetAuthorizationStateAsync(string authorizationId, CancellationToken ct)
    {
        try
        {
            return await GetAuthorizationStateAsync(authorizationId, ct);
        }
        catch (AppException)
        {
            return (null, null);
        }
    }

    public async Task<RefundResponse> RefundOrderAsync(string? buyerId, int orderId, RefundOrderRequest request, string? idempotencyKeyHeader, CancellationToken cancellationToken)
    {
        var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey) ? request.IdempotencyKey.Trim() : idempotencyKeyHeader?.Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new AppValidationException("A caller-supplied idempotency key is required via the Idempotency-Key header or the idempotencyKey body field.", "idempotency_key_required");
        }
        if (idempotencyKey.Length > 200)
        {
            throw new AppValidationException("Idempotency key must be 200 characters or fewer.");
        }

        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, buyerId, cancellationToken);
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId) || order.FulfilmentState != FulfilmentState.Fulfilled)
            {
                throw new AppConflictException("Order must be fulfilled and captured before it can be refunded.");
            }

            var existing = await _db.Refunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
            if (existing is not null)
            {
                return BuildRefundResponse(existing, payment);
            }

            var captured = payment.CapturedAmount ?? 0m;
            var remaining = captured - payment.RefundedAmount;
            if (remaining <= 0)
            {
                throw new AppConflictException("This order has already been fully refunded.", "already_refunded");
            }

            var amount = request.Amount ?? remaining;
            amount = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
            if (amount <= 0)
            {
                throw new AppValidationException("Refund amount must be greater than zero.");
            }
            if (amount > remaining)
            {
                throw new AppConflictException($"Refund amount {amount:0.00} exceeds the remaining refundable amount {remaining:0.00}.", "refund_exceeds_captured");
            }

            var claimKey = $"refund:{orderId}:{idempotencyKey}";
            var claim = await TryClaimAsync(claimKey, "refund", orderId, cancellationToken);
            if (claim is null)
            {
                await _db.Entry(payment).ReloadAsync(cancellationToken);
                existing = await _db.Refunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
                if (existing is not null)
                {
                    return BuildRefundResponse(existing, payment);
                }

                var existingClaim = await _db.PaymentOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == claimKey, cancellationToken);
                if (existingClaim?.Status == "Unknown")
                {
                    var settled = await TrySettleRefundFromOrderAsync(order, payment, idempotencyKey, claimKey, amount, cancellationToken);
                    if (settled is not null) return settled;
                    throw new AppUnknownOutcomeException("The earlier refund with this idempotency key has an unknown outcome; PayPal has not reported it yet.");
                }

                throw new AppConflictException("A refund with this idempotency key is already in progress.", "refund_in_progress");
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? _settings.Currency.ToUpperInvariant() : payment.Currency;
            var customId = RefundCustomId(payment.InvoiceId, idempotencyKey);
            try
            {
                var refund = await _client.Payments.RefundCapturedPayment(
                    new RefundCapturedPaymentRequest
                    {
                        CaptureId = payment.CaptureId!,
                        Body = new RefundRequest
                        {
                            Amount = new Money { CurrencyCode = currency, Value = MoneyFormatting.Format(amount, currency) },
                            CustomId = customId,
                            InvoiceId = payment.InvoiceId
                        },
                        PayPalRequestId = DeterministicRequestId($"esw-{payment.InvoiceId}-refund-{ShortHash(idempotencyKey)}"),
                        Prefer = "return=representation"
                    },
                    NoRetry,
                    cancellationToken);

                if (string.IsNullOrWhiteSpace(refund.Id))
                {
                    await ReleaseClaimAsync(claim, cancellationToken);
                    throw new AppProviderException("RefundCapturedPayment succeeded but PayPal did not return a refund id.", "missing_refund_id", 502);
                }

                var refundedAmount = MoneyFormatting.Parse(refund.Amount?.Value);
                if (refundedAmount <= 0) refundedAmount = amount;
                var record = new RefundRecord(orderId, payment.Id, refund.Id, idempotencyKey, refundedAmount, currency, refund.Status?.Value ?? "PENDING");
                _db.Refunds.Add(record);
                payment.SetRefunded(refundedAmount);
                order.MarkRefunded(payment.Status == "Refunded");
                claim.Complete();
                await _db.SaveChangesAsync(cancellationToken);

                _logger.LogInformation("Refunded order {OrderId}: refund {RefundId}, amount {Amount} {Currency}, total refunded {TotalRefunded}",
                    orderId, refund.Id, refundedAmount, currency, payment.RefundedAmount);

                return BuildRefundResponse(record, payment);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                if (ex.Error.TryGetError(out var error))
                {
                    if ((int)ex.StatusCode == 409)
                    {
                        throw new AppConflictException($"PayPal rejected the refund: {error.Name}: {error.Message}", "refund_conflict");
                    }
                    throw PayPalErrorMapper.FromError("RefundCapturedPayment", error, (int)ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw PayPalErrorMapper.FromRaw("RefundCapturedPayment", noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw PayPalErrorMapper.FromRaw("RefundCapturedPayment", raw);
                }
                throw PayPalErrorMapper.FromTransport("RefundCapturedPayment", ex);
            }
            catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
            {
                var settled = await TrySettleRefundFromOrderAsync(order, payment, idempotencyKey, claimKey, amount, cancellationToken);
                if (settled is not null) return settled;

                var trackedClaim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claimKey, cancellationToken);
                trackedClaim?.MarkUnknown("RefundCapturedPayment outcome unknown");
                await _db.SaveChangesAsync(cancellationToken);
                throw new AppUnknownOutcomeException("Refund outcome is unknown after a transport failure; retry with the same idempotency key to reconcile.");
            }
            catch (SdkException ex)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw PayPalErrorMapper.FromTransport("RefundCapturedPayment", ex);
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<RefundResponse?> TrySettleRefundFromOrderAsync(
        EshopOrder order,
        PaymentRecord payment,
        string idempotencyKey,
        string claimKey,
        decimal expectedAmount,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payment.PayPalOrderId)) return null;
        try
        {
            var payPalOrder = await _client.Orders.GetOrder(new GetOrderRequest { Id = payment.PayPalOrderId }, NoRetry, ct);
            var customId = RefundCustomId(payment.InvoiceId, idempotencyKey);
            var refund = ExtractRefund(payPalOrder.PurchaseUnits, customId);
            if (refund is null) return null;

            var existing = await _db.Refunds.FirstOrDefaultAsync(r => r.OrderId == order.Id && r.IdempotencyKey == idempotencyKey, ct);
            if (existing is not null) return BuildRefundResponse(existing, payment);

            var refundedAmount = MoneyFormatting.Parse(refund.Amount?.Value);
            if (refundedAmount <= 0) refundedAmount = expectedAmount;
            var record = new RefundRecord(order.Id, payment.Id, refund.Id ?? string.Empty, idempotencyKey, refundedAmount, payment.Currency, refund.Status?.Value ?? "PENDING");
            _db.Refunds.Add(record);
            payment.SetRefunded(refundedAmount);
            order.MarkRefunded(payment.Status == "Refunded");
            var trackedClaim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claimKey, ct);
            trackedClaim?.Complete();
            await _db.SaveChangesAsync(ct);
            return BuildRefundResponse(record, payment);
        }
        catch (ApiException<GetOrderError>)
        {
            return null;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    public async Task<List<MyOrderResponse>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Where(p => orderIds.Contains(p.OrderId)).ToListAsync(cancellationToken);
        var refunds = await _db.Refunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(cancellationToken);
        var paymentsByOrder = payments.GroupBy(p => p.OrderId).ToDictionary(g => g.Key, g => g.First());
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        return orders.Select(order =>
        {
            paymentsByOrder.TryGetValue(order.Id, out var payment);
            refundsByOrder.TryGetValue(order.Id, out var orderRefunds);
            var currency = payment?.Currency ?? _settings.Currency.ToUpperInvariant();
            return new MyOrderResponse
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = currency,
                PaymentState = order.PaymentState.ToString(),
                FulfilmentState = order.FulfilmentState.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                InvoiceId = payment?.InvoiceId,
                AuthorizationId = payment?.AuthorizationId,
                AuthorizationStatus = payment?.AuthorizationStatus,
                CaptureId = payment?.CaptureId,
                CaptureStatus = payment?.CaptureStatus,
                CapturedAmount = payment?.CapturedAmount,
                PayPalFee = payment?.PayPalFee,
                NetAmount = payment?.NetAmount,
                RefundedAmount = payment?.RefundedAmount ?? 0m,
                Refunds = orderRefunds?.Select(r => new MyOrderRefundResponse
                {
                    RefundId = r.PayPalRefundId,
                    Amount = r.Amount,
                    Status = r.Status,
                    CreatedAt = r.CreatedAt
                }).ToList() ?? new List<MyOrderRefundResponse>()
            };
        }).ToList();
    }

    private async Task<EshopOrder> LoadOrderAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyerId is not null && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)))
        {
            throw new AppNotFoundException("Order was not found.");
        }
        return order;
    }

    private async Task<PaymentOperationClaim?> TryClaimAsync(string key, string operationType, int? orderId, CancellationToken ct)
    {
        var claim = new PaymentOperationClaim(key, operationType, orderId);
        _db.PaymentOperationClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return claim;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return null;
        }
        catch (InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return null;
        }
    }

    private async Task ReleaseClaimAsync(PaymentOperationClaim claim, CancellationToken ct)
    {
        try
        {
            var tracked = _db.PaymentOperationClaims.Local.Contains(claim)
                ? claim
                : await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claim.Key, ct);
            if (tracked is null) return;
            _db.PaymentOperationClaims.Remove(tracked);
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static (string? Id, string? Status, DateTimeOffset? ExpiresAt) ExtractAuthorization(IReadOnlyList<PurchaseUnit>? purchaseUnits)
    {
        var authorization = purchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        DateTimeOffset? expires = null;
        if (!string.IsNullOrWhiteSpace(authorization?.ExpirationTime) && DateTimeOffset.TryParse(authorization.ExpirationTime, out var parsed))
        {
            expires = parsed;
        }
        return (authorization?.Id, authorization?.Status?.Value, expires);
    }

    private static (string? Id, string? Status, Money? Amount, SellerReceivableBreakdown? SellerReceivableBreakdown) ExtractCapture(IReadOnlyList<PurchaseUnit>? purchaseUnits)
    {
        var capture = purchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        return (capture?.Id, capture?.Status?.Value, capture?.Amount, capture?.SellerReceivableBreakdown);
    }

    private static Refund? ExtractRefund(IReadOnlyList<PurchaseUnit>? purchaseUnits, string customId)
    {
        return purchaseUnits?
            .SelectMany(u => u.Payments?.Refunds ?? Array.Empty<Refund>())
            .FirstOrDefault(r => string.Equals(r.CustomId, customId, StringComparison.Ordinal));
    }

    private static bool IsPayerActionRequired(OrderStatus? status, IReadOnlyList<LinkDescription>? links)
    {
        if (status == OrderStatus.PayerActionRequired) return true;
        return links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)
            || string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static string DeterministicRequestId(string value)
    {
        var hash = ShortHash(value);
        var prefix = value.Length > 70 ? value[..70] : value;
        return $"{prefix}-{hash}";
    }

    private static string RefundCustomId(string invoiceId, string idempotencyKey) =>
        $"{invoiceId}-R-{ShortHash(idempotencyKey)}";

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    private static PaymentResultResponse BuildResult(EshopOrder order, PaymentRecord payment, bool reauthorized) => new()
    {
        OrderId = order.Id,
        PaymentState = order.PaymentState.ToString(),
        FulfilmentState = order.FulfilmentState.ToString(),
        PayPalOrderId = payment.PayPalOrderId,
        AuthorizationId = payment.AuthorizationId,
        AuthorizationStatus = payment.AuthorizationStatus,
        AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
        CaptureId = payment.CaptureId,
        CaptureStatus = payment.CaptureStatus,
        CapturedAmount = payment.CapturedAmount,
        PayPalFee = payment.PayPalFee,
        NetAmount = payment.NetAmount,
        RefundedAmount = payment.RefundedAmount,
        Total = order.Total(),
        Currency = payment.Currency,
        Reauthorized = reauthorized
    };

    private static RefundResponse BuildRefundResponse(RefundRecord refund, PaymentRecord payment)
    {
        var captured = payment.CapturedAmount ?? 0m;
        return new RefundResponse
        {
            RefundId = refund.PayPalRefundId,
            OrderId = refund.OrderId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            TotalRefundedAmount = payment.RefundedAmount,
            RemainingRefundableAmount = captured - payment.RefundedAmount,
            IdempotencyKey = refund.IdempotencyKey
        };
    }
}
