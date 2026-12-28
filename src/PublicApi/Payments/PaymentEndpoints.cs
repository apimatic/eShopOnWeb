using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CreateOrderBody(System.Collections.Generic.List<OrderLineRequest>? Items, AddressDto? ShipToAddress);
public class PayBody
{
    public CardDetails? Card { get; set; }
    public string? PaymentMethodId { get; set; }
    // Flat card fields are accepted too, for callers that do not nest them.
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }

    public CardDetails? EffectiveCard => Card ?? (Number is null ? null : new CardDetails { Name = Name, Number = Number, Expiry = Expiry, SecurityCode = SecurityCode });
    public override string ToString() => "PayBody(redacted)";
}
public class SaveCardBody : PayBody { }
public record RefundBody(string? IdempotencyKey, decimal? Amount);

internal static class Caller
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string Owner(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name ?? throw new PaymentException(401, "UNAUTHENTICATED", "The caller could not be identified from the token.");
}

/// <summary>POST /api/orders — place an order from catalog items (awaiting payment).</summary>
public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (CreateOrderBody body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                var order = await svc.CreateOrderAsync(Caller.Owner(user), body.Items, body.ShipToAddress, ct);
                return Results.Created($"api/my-orders", order);
            })
            .Produces<OrderDto>(201)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/pay — authorize (hold) the order total with a card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int orderId, PayBody body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.PayAsync(Caller.Owner(user), orderId, body.EffectiveCard, body.PaymentMethodId, ct)))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/fulfil — operator: capture the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Scheme)] async (int orderId, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.FulfilAsync(orderId, ct)))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/cancel — operator: release the hold before fulfilment.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Scheme)] async (int orderId, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.CancelAsync(orderId, ct)))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/refunds — the shopper returns a fulfilled order (full or partial refund).</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int orderId, RefundBody? body, HttpRequest http, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                var key = body?.IdempotencyKey ?? http.Headers["Idempotency-Key"].ToString();
                var (refund, order) = await svc.RefundAsync(Caller.Owner(user), orderId, key, body?.Amount, ct);
                return Results.Ok(new { refundId = refund.RefundId, refund, order });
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
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(new { orders = await svc.MyOrdersAsync(Caller.Owner(user), ct) }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/reconciliation?from=&amp;to= — operator: PayPal's transactions vs eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Scheme)] async (string? from, string? to, PaymentService svc, CancellationToken ct) =>
            {
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f) ||
                    !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                    throw PaymentException.Invalid("'from' and 'to' must be ISO-8601 date-times.");
                return Results.Ok(await svc.ReconcileAsync(f, t, ct));
            })
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/payment-methods — save a card for the signed-in shopper (vaulted at PayPal).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (SaveCardBody body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                var saved = await svc.SaveCardAsync(Caller.Owner(user), body.EffectiveCard, ct);
                return Results.Created($"api/payment-methods", saved);
            })
            .Produces<PaymentMethodDto>(201)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/payment-methods — the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await svc.ListCardsAsync(Caller.Owner(user), ct) }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId} — remove one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                await svc.DeleteCardAsync(Caller.Owner(user), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}
