using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Auth
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the token only.</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new PaymentException(401, "unauthorized", "Unknown caller.");
}

/// <summary>Places an order from catalog items (prices come from the catalog); starts awaiting payment.</summary>
public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (CreateOrderInput request, ClaimsPrincipal user, OrderService orders) =>
                Results.Json(await orders.CreateAsync(Auth.Caller(user), request), statusCode: 201))
            .Produces<OrderDto>(201).WithTags("PaymentEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total with a one-off card or one of the shopper's saved cards.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int orderId, PayRequest request, ClaimsPrincipal user, PaymentService payments) =>
                Results.Ok(await payments.PayAsync(Auth.Caller(user), orderId, request)))
            .Produces<OrderDto>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled and captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int orderId, PaymentService payments) =>
                Results.Ok(await payments.FulfilAsync(orderId)))
            .Produces<OrderDto>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: cancels an unfulfilled order and releases any held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int orderId, PaymentService payments) =>
                Results.Ok(await payments.CancelAsync(orderId)))
            .Produces<OrderDto>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Refunds (part of) the captured payment of the caller's own order. Idempotent on the caller's key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int orderId, RefundInput? request, HttpRequest http, ClaimsPrincipal user, PaymentService payments) =>
            {
                string? header = http.Headers["Idempotency-Key"];
                if (string.IsNullOrWhiteSpace(header)) header = http.Headers["X-Idempotency-Key"];
                return Results.Ok(await payments.RefundAsync(Auth.Caller(user), orderId, request ?? new RefundInput(), header));
            })
            .Produces<RefundResult>().WithTags("PaymentEndpoints");
    }
}

/// <summary>The caller's own orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (ClaimsPrincipal user, OrderService orders, CancellationToken ct) =>
                Results.Ok(await orders.ListMineAsync(Auth.Caller(user), ct)))
            .Produces<System.Collections.Generic.List<OrderDto>>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: PayPal's transaction record for a range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (string? from, string? to, ReconciliationService recon) =>
            {
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f)
                    || !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                    throw new PaymentException(400, "invalid_range", "'from' and 'to' are required ISO-8601 date-times.");
                return Results.Ok(await recon.RunAsync(f, t));
            })
            .Produces<ReconciliationReport>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Saved cards: save (vault), list and remove - always the caller's own.</summary>
public class SavedCardEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (SaveCardRequest request, ClaimsPrincipal user, CardService cards) =>
                Results.Json(await cards.SaveAsync(Auth.Caller(user), request.Effective), statusCode: 201))
            .Produces<SavedCardDto>(201).WithTags("PaymentEndpoints");

        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (ClaimsPrincipal user, CardService cards) =>
                Results.Ok(await cards.ListAsync(Auth.Caller(user))))
            .Produces<System.Collections.Generic.List<SavedCardDto>>().WithTags("PaymentEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (string paymentMethodId, ClaimsPrincipal user, CardService cards) =>
            {
                await cards.DeleteAsync(Auth.Caller(user), paymentMethodId);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}
