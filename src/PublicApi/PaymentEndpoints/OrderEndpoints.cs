using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    /// <summary>The shopper's identity always comes from the JWT, never from the request.</summary>
    public static string Owner(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "UNAUTHENTICATED", "No identity in token.");
}

/// <summary>POST /api/orders - place an order from catalog items; starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService payments) =>
            {
                var order = await payments.PlaceOrderAsync(Caller.Owner(user), request);
                return Results.Created($"api/my-orders", order);
            })
            .Produces<OrderInfo>(201)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/pay - authorize (hold) the order total; nothing is captured.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService payments) =>
                Results.Ok(await payments.PayAsync(Caller.Owner(user), orderId, request)))
            .Produces<OrderInfo>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/fulfil - operator: capture the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments) => Results.Ok(await payments.FulfilAsync(orderId)))
            .Produces<OrderInfo>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/cancel - operator: release the held funds before fulfilment.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments) => Results.Ok(await payments.CancelAsync(orderId)))
            .Produces<OrderInfo>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/refunds - refund a captured payment, in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService payments) =>
            {
                var (order, refund) = await payments.RefundAsync(Caller.Owner(user), orderId, request);
                return Results.Ok(new
                {
                    refundId = refund.RefundId,
                    status = refund.Status,
                    amount = refund.Amount,
                    idempotencyKey = refund.IdempotencyKey,
                    createdAt = refund.CreatedAt,
                    order
                });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/my-orders - the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.MyOrdersAsync(Caller.Owner(user), ct)))
            .WithTags("PaymentEndpoints");
    }
}
