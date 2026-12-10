using System;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

internal static class Caller
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The shopper's identity is the name claim of the JWT; it is the only identity source.</summary>
    public static string Buyer(ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name ? name : throw new PaymentException(401, "unauthenticated", "No shopper identity in the token.");
}

/// <summary>Places an order from catalog items; the order starts awaiting payment.</summary>
public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (CreateOrderRequestDto request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var order = await payments.CreateOrderAsync(Caller.Buyer(user), request, ct);
                return Results.Created($"api/my-orders#{order.OrderId}", order);
            })
            .Produces<OrderDto>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total with a one-off card or a saved card. Nothing is captured.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, PayRequestDto request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.PayAsync(Caller.Buyer(user), orderId, request, ct)))
            .Produces<OrderDto>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled and captures the authorized money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (int orderId, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.FulfilAsync(orderId, ct)))
            .Produces<OrderDto>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels an unfulfilled order and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (int orderId, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.CancelAsync(orderId, ct)))
            .Produces<OrderDto>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Refunds (fully or partly) the captured payment of the caller's own fulfilled order, once per idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, RefundRequestDto? request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.RefundAsync(Caller.Buyer(user), orderId, request ?? new RefundRequestDto(), idempotencyKey, ct)))
            .Produces<RefundResultDto>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.MyOrdersAsync(Caller.Buyer(user), ct)))
            .Produces<OrderDto[]>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: PayPal's own transaction record for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (string? from, string? to, IPaymentService payments, CancellationToken ct) =>
            {
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    throw new PaymentException(400, "invalid_range", "'from' and 'to' are required ISO-8601 date-times.");
                return Results.Ok(await payments.ReconcileAsync(f, t, ct));
            })
            .Produces<ReconciliationReportDto>()
            .WithTags("OrderEndpoints");
    }

    // a '+' offset arrives from a query string as a space
    private static bool TryParse(string? s, out DateTimeOffset value)
        => DateTimeOffset.TryParse(s?.Trim().Replace(' ', '+'), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
}
