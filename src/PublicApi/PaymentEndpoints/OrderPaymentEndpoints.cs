using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The signed-in shopper, always taken from the token.</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new PaymentException(401, "The token carries no user name.", "unauthenticated");

    /// <summary>
    /// Whole-call budget for a PayPal-facing action. A write runs on the budget alone so a caller that hangs up
    /// cannot cut it off after PayPal may have acted; its retry then finds PayPal's record.
    /// </summary>
    public static CancellationTokenSource WriteBudget() => new(TimeSpan.FromSeconds(60));

    public static CancellationTokenSource ReadBudget(HttpContext http)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        return cts;
    }
}

/// <summary>Places an order from catalog items. The order starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (PlaceOrderRequest request, HttpContext http, OrderPlacementService orders) =>
            {
                using var cts = Caller.WriteBudget();
                var order = await orders.PlaceAsync(Caller.Buyer(http.User), request, cts.Token);
                return Results.Created($"api/orders/{order.OrderId}", order);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total with card details or a saved card. Does not take the money.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, PayRequest request, HttpContext http, PaymentService payments) =>
            {
                using var cts = Caller.WriteBudget();
                return Results.Ok(await payments.PayAsync(orderId, Caller.Buyer(http.User), request, cts.Token));
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled and captures the authorized money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (int orderId, PaymentService payments) =>
            {
                using var cts = Caller.WriteBudget();
                return Results.Ok(await payments.FulfilAsync(orderId, cts.Token));
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (int orderId, PaymentService payments) =>
            {
                using var cts = Caller.WriteBudget();
                return Results.Ok(await payments.CancelAsync(orderId, cts.Token));
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Refunds a fulfilled order, in full or in part, under a caller supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, RefundOrderRequest request, HttpContext http, PaymentService payments) =>
            {
                using var cts = Caller.WriteBudget();
                var headerKey = http.Request.Headers["Idempotency-Key"].ToString();
                var result = await payments.RefundAsync(orderId, Caller.Buyer(http.User), request, headerKey, cts.Token);
                return Results.Ok(result);
            })
            .Produces<RefundResultView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (HttpContext http, OrderPlacementService orders) =>
            {
                using var cts = Caller.ReadBudget(http);
                return Results.Ok(new { orders = await orders.ListMineAsync(Caller.Buyer(http.User), cts.Token) });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: PayPal's own transaction record for a date range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Jwt)] async (string? from, string? to, HttpContext http, ReconciliationService reconciliation) =>
            {
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    throw PaymentException.BadRequest("'from' and 'to' are required ISO-8601 date-times.");
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, cts.Token);
                return Results.Ok(await reconciliation.RunAsync(f, t, linked.Token));
            })
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    private static bool TryParse(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s?.Replace(' ', '+'), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
}
