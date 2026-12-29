using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the token (the same user name the app stores as Order.BuyerId).</summary>
    public static string Id(ClaimsPrincipal user)
        => user.Identity?.Name ?? throw new PaymentException(401, "The token carries no user identity.");
}

/// <summary>POST /api/orders — place an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Shopper)] async (CreateOrderBody body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct)
                => Results.Ok(await svc.CreateOrderAsync(Caller.Id(user), body, ct)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/pay — authorize (hold) the order total; nothing is captured.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Caller.Shopper)] async (int orderId, PayBody body, ClaimsPrincipal user, PaymentService svc)
                => Results.Ok(await svc.PayAsync(Caller.Id(user), orderId, body)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/fulfil — operator: capture the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.Shopper)] async (int orderId, PaymentService svc)
                => Results.Ok(await svc.FulfilAsync(orderId)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/cancel — operator: release the hold before fulfilment.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.Shopper)] async (int orderId, PaymentService svc)
                => Results.Ok(await svc.CancelAsync(orderId)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/refunds — refund a captured payment, in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Shopper)] async (int orderId, RefundBody body, ClaimsPrincipal user, PaymentService svc) =>
            {
                var (order, refund) = await svc.RefundAsync(Caller.Id(user), orderId, body);
                return Results.Ok(new { refundId = refund.PayPalRefundId, refund, order });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/my-orders — the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Shopper)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct)
                => Results.Ok(await svc.MyOrdersAsync(Caller.Id(user), ct)))
            .Produces<OrderView[]>().WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/reconciliation?from=&amp;to= — operator: PayPal's transactions lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.Shopper)] async (
                [FromQuery(Name = "from")] string? from, [FromQuery(Name = "to")] string? to, ReconciliationService svc, CancellationToken ct) =>
            {
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    throw PaymentException.Invalid("'from' and 'to' are required ISO-8601 date-times.");
                return Results.Ok(await svc.RunAsync(f, t, ct));
            })
            .Produces<ReconciliationReport>().WithTags("PaymentEndpoints");
    }

    // An offset-less value is read as UTC.
    private static bool TryParse(string? s, out DateTimeOffset value)
        => DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out value);
}
