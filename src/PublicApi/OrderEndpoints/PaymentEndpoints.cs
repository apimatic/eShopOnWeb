using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value
        ?? throw new PaymentException(401, "The token carries no user identity.");
}

public record PlaceOrderRequest(List<OrderLineRequest>? Items, ShipToRequest? ShipTo);
public record PayOrderRequest(CardDetails? Card, string? PaymentMethodId);
public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey);

/// <summary>Places an order (awaiting payment) from catalog item ids and quantities.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (PlaceOrderRequest request, ClaimsPrincipal user, OrderPlacementService svc, CancellationToken ct) =>
            {
                var (id, total) = await svc.PlaceAsync(Auth.Buyer(user), request.Items, request.ShipTo, ct);
                return Results.Created($"api/my-orders", new { orderId = id, total, status = "AwaitingPayment" });
            })
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total with a one-off card or a saved card. Does not capture.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.PayAsync(Auth.Buyer(user), orderId, request.Card, request.PaymentMethodId, ct)))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled and captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int orderId, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.FulfilAsync(orderId, ct)))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int orderId, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.CancelAsync(orderId, ct)))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Refunds a captured payment, fully or partly, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int orderId, RefundOrderRequest request, HttpRequest http, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                var key = !string.IsNullOrWhiteSpace(request.IdempotencyKey) ? request.IdempotencyKey : (string?)http.Headers["Idempotency-Key"];
                return Results.Ok(await svc.RefundAsync(Auth.Buyer(user), orderId, request.Amount, key, ct));
            })
            .WithTags("OrderEndpoints");
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (ClaimsPrincipal user, OrderPlacementService svc, CancellationToken ct) =>
                Results.Ok(new { orders = await svc.MyOrdersAsync(Auth.Buyer(user), ct) }))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: PayPal's transaction list for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (string? from, string? to, ReconciliationService svc, CancellationToken ct) =>
                Results.Ok(await svc.RunAsync(from, to, ct)))
            .WithTags("OrderEndpoints");
    }
}
