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

internal static class EndpointAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The signed-in shopper, taken from the token (never from the request).</summary>
    public static string? Shopper(ClaimsPrincipal user) => user.Identity?.Name;
}

/// <summary>Places an order from catalog items; the order starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async
            (ClaimsPrincipal user, PlaceOrderRequest request, PaymentService payments) =>
            {
                var shopper = EndpointAuth.Shopper(user);
                if (shopper is null) return Results.Unauthorized();
                var order = await payments.PlaceOrderAsync(shopper, request);
                return Results.Created($"api/my-orders#{order.OrderId}", order);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Lists the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async
            (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var shopper = EndpointAuth.Shopper(user);
                if (shopper is null) return Results.Unauthorized();
                return Results.Ok(await payments.MyOrdersAsync(shopper, ct));
            })
            .Produces<System.Collections.Generic.IReadOnlyList<OrderView>>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Authorizes (holds, does not take) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async
            (int orderId, ClaimsPrincipal user, PayOrderRequest request, PaymentService payments) =>
            {
                var shopper = EndpointAuth.Shopper(user);
                if (shopper is null) return Results.Unauthorized();
                return Results.Ok(await payments.PayAsync(shopper, orderId, request));
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled, which is when the held money is captured.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = EndpointAuth.Admins, AuthenticationSchemes = EndpointAuth.Scheme)] async
            (int orderId, PaymentService payments) => Results.Ok(await payments.FulfilAsync(orderId)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment; the held funds are released.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = EndpointAuth.Admins, AuthenticationSchemes = EndpointAuth.Scheme)] async
            (int orderId, PaymentService payments) => Results.Ok(await payments.CancelAsync(orderId)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Refunds the captured payment of the caller's order, in full or in part, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async
            (int orderId, ClaimsPrincipal user, RefundOrderRequest request, [FromHeader(Name = "Idempotency-Key")] string? headerKey,
                PaymentService payments) =>
            {
                var shopper = EndpointAuth.Shopper(user);
                if (shopper is null) return Results.Unauthorized();
                var effective = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? request with { IdempotencyKey = headerKey } : request;
                var result = await payments.RefundAsync(shopper, orderId, effective);
                return Results.Created($"api/orders/{orderId}/refunds/{result.RefundId}", result);
            })
            .Produces<RefundResult>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}
