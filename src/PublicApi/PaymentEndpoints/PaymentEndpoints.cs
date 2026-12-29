using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(PaymentFailure.Invalid, "The token carries no user name.");
}

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (PlaceOrderRequest request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var order = await payments.PlaceOrderAsync(Caller.BuyerId(user), request.Items ?? new(), request.ShipToAddress, ct);
                return Results.Created($"api/my-orders", order);
            }).Produces<OrderView>(201).WithTags("PaymentEndpoints");
}

/// <summary>Authorizes (holds) the order total with a card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var buyer = Caller.BuyerId(user);
                if ((request.Card is null) == (request.PaymentMethodId is null))
                    throw new PaymentException(PaymentFailure.Invalid, "Send either 'card' or 'paymentMethodId', not both and not neither.");
                var order = request.Card is not null
                    ? await payments.PayWithCardAsync(buyer, orderId, request.Card, ct)
                    : await payments.PayWithSavedCardAsync(buyer, orderId, request.PaymentMethodId!.Value, ct);
                return Results.Ok(order);
            }).Produces<OrderView>().WithTags("PaymentEndpoints");
}

/// <summary>Operator: marks the order fulfilled and captures the money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (int orderId, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.FulfilAsync(orderId, ct))).Produces<OrderView>().WithTags("PaymentEndpoints");
}

/// <summary>Operator: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (int orderId, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.CancelAsync(orderId, ct))).Produces<OrderView>().WithTags("PaymentEndpoints");
}

/// <summary>Refunds a fulfilled order, in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, RefundOrderRequest? request, HttpContext http, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var key = request?.IdempotencyKey;
                if (string.IsNullOrWhiteSpace(key)) key = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
                var refund = await payments.RefundAsync(Caller.BuyerId(user), orderId, key ?? "", request?.Amount, request?.Reason, ct);
                return Results.Ok(refund);
            }).Produces<RefundView>().WithTags("PaymentEndpoints");
}

/// <summary>The caller's orders with payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.GetOrdersAsync(Caller.BuyerId(user), ct))).Produces<OrderView[]>().WithTags("PaymentEndpoints");
}

/// <summary>Operator: PayPal's transactions for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (string? from, string? to, IPaymentService payments, CancellationToken ct) =>
            {
                static DateTimeOffset Parse(string? s, string name)
                {
                    if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d))
                        throw new PaymentException(PaymentFailure.Invalid, $"'{name}' must be an ISO-8601 date-time.");
                    return d.ToUniversalTime();
                }
                return Results.Ok(await payments.ReconcileAsync(Parse(from, "from"), Parse(to, "to"), ct));
            }).Produces<ReconciliationReport>().WithTags("PaymentEndpoints");
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (SaveCardRequest request, HttpContext http, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var key = request.IdempotencyKey;
                if (string.IsNullOrWhiteSpace(key)) key = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
                var card = new CardDetails { Name = request.Name, Number = request.Number, Expiry = request.Expiry, SecurityCode = request.SecurityCode };
                var saved = await payments.SaveCardAsync(Caller.BuyerId(user), card, key, ct);
                return Results.Created($"api/payment-methods", saved);
            }).Produces<SavedCardView>(201).WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.GetSavedCardsAsync(Caller.BuyerId(user), ct))).Produces<SavedCardView[]>().WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int paymentMethodId, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                await payments.DeleteSavedCardAsync(Caller.BuyerId(user), paymentMethodId, ct);
                return Results.NoContent();
            }).WithTags("PaymentEndpoints");
}
