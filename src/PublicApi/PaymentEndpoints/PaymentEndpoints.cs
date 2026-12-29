using System;
using System.Collections.Generic;
using System.Globalization;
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

internal static class Caller
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The shopper identity is the token's name claim (what the existing Order.BuyerId holds).</summary>
    public static string Id(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentException(401, "The token carries no user identity.");
}

public record PlaceOrderRequest(string Caller, CreateOrderPayload Body);
public record OrderActionRequest(string Caller, int OrderId);
public record PayOrderRequest(string Caller, int OrderId, PayOrderPayload Body);
public record RefundOrderRequest(string Caller, int OrderId, RefundPayload Body);
public record SaveCardRequest(string Caller, SavePaymentMethodPayload Body);
public record DeleteCardRequest(string Caller, string PaymentMethodId);
public record ReconciliationRequest(string? From, string? To);

/// <summary>POST /api/orders: place an order from catalog items (shopper).</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (CreateOrderPayload body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PlaceOrderRequest(Caller.Id(user), body), svc, ct))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService svc) => HandleAsync(request, svc, CancellationToken.None);

    private async Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService svc, CancellationToken ct)
    {
        var view = await svc.CreateOrderAsync(request.Caller, request.Body, ct);
        // orderId is the top-level identifier of the created order
        return Results.Created($"/api/my-orders", view);
    }
}

/// <summary>POST /api/orders/{orderId}/pay: authorize (hold) the order total (shopper).</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, PayOrderPayload body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await Run(new PayOrderRequest(Caller.Id(user), orderId, body), svc, ct))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(PayOrderRequest request, PaymentService svc) => Run(request, svc, CancellationToken.None);

    private static async Task<IResult> Run(PayOrderRequest r, PaymentService svc, CancellationToken ct) =>
        Results.Ok(await svc.PayAsync(r.Caller, r.OrderId, r.Body, ct));
}

/// <summary>POST /api/orders/{orderId}/fulfil: capture the held funds (administrators).</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (int orderId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.FulfilAsync(orderId, ct)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService svc) =>
        Results.Ok(await svc.FulfilAsync(request.OrderId, CancellationToken.None));
}

/// <summary>POST /api/orders/{orderId}/cancel: release the held funds before fulfilment (administrators).</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (int orderId, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.CancelAsync(orderId, ct)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService svc) =>
        Results.Ok(await svc.CancelAsync(request.OrderId, CancellationToken.None));
}

/// <summary>POST /api/orders/{orderId}/refunds: refund a captured payment, in full or part (shopper, own orders).</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, RefundPayload body, HttpRequest http, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                // The key may also arrive as an Idempotency-Key header.
                var key = body.IdempotencyKey ?? http.Headers["Idempotency-Key"].ToString();
                return await Run(new RefundOrderRequest(Caller.Id(user), orderId, body with { IdempotencyKey = key }), svc, ct);
            })
            .Produces<RefundResult>().WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService svc) => Run(request, svc, CancellationToken.None);

    private static async Task<IResult> Run(RefundOrderRequest r, PaymentService svc, CancellationToken ct)
    {
        // refundId is a top-level field of the response
        return Results.Ok(await svc.RefundAsync(r.Caller, r.OrderId, r.Body, ct));
    }
}

/// <summary>GET /api/my-orders: the caller's orders with payment state (shopper).</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, string, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(new { orders = await svc.MyOrdersAsync(Caller.Id(user), ct) }))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string caller, PaymentService svc) =>
        Results.Ok(new { orders = await svc.MyOrdersAsync(caller, CancellationToken.None) });
}

/// <summary>GET /api/reconciliation?from&amp;to: PayPal's transactions vs eShop orders (administrators).</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (string? from, string? to, PaymentService svc, CancellationToken ct) =>
                await Run(new ReconciliationRequest(from, to), svc, ct))
            .Produces<ReconciliationReport>().WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(ReconciliationRequest request, PaymentService svc) => Run(request, svc, CancellationToken.None);

    private static DateTimeOffset Parse(string? value, string name)
    {
        // '+' in a query string arrives as a space
        if (value is not null && DateTimeOffset.TryParse(value.Trim().Replace(' ', '+'), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t))
            return t;
        throw new PaymentException(400, $"'{name}' must be an ISO-8601 date-time.");
    }

    private static async Task<IResult> Run(ReconciliationRequest r, PaymentService svc, CancellationToken ct) =>
        Results.Ok(await svc.ReconcileAsync(Parse(r.From, "from"), Parse(r.To, "to"), ct));
}

/// <summary>POST /api/payment-methods: save (vault) a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (SavePaymentMethodPayload body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Created("/api/payment-methods", await svc.SaveCardAsync(Caller.Id(user), body, ct)))
            .Produces<SavedCardView>().WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SaveCardRequest request, PaymentService svc) =>
        Results.Created("/api/payment-methods", await svc.SaveCardAsync(request.Caller, request.Body, CancellationToken.None));
}

/// <summary>GET /api/payment-methods: the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, string, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await svc.ListCardsAsync(Caller.Id(user), ct) }))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string caller, PaymentService svc) =>
        Results.Ok(new { paymentMethods = await svc.ListCardsAsync(caller, CancellationToken.None) });
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId}: remove one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeleteCardRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                await svc.DeleteCardAsync(Caller.Id(user), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeleteCardRequest request, PaymentService svc)
    {
        await svc.DeleteCardAsync(request.Caller, request.PaymentMethodId, CancellationToken.None);
        return Results.NoContent();
    }
}
