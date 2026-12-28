using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.CommonEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderLineDto { public int CatalogItemId { get; set; } public int Quantity { get; set; } }
public class ShipToDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}
public class PlaceOrderBody { public List<OrderLineDto>? Items { get; set; } public ShipToDto? ShipToAddress { get; set; } }
public record Authenticated<T>(string User, T Body);

/// <summary>Places an order from catalog items (state: awaiting payment).</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, Authenticated<PlaceOrderBody>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Jwt)] async (PlaceOrderBody body, ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new Authenticated<PlaceOrderBody>(Caller(user), body), svc))
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(Authenticated<PlaceOrderBody> request, PaymentService svc)
    {
        var b = request.Body;
        var ship = b.ShipToAddress is { } a && !string.IsNullOrWhiteSpace(a.Street)
            ? new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address(a.Street!, a.City ?? "n/a", a.State ?? "", a.Country ?? "n/a", a.ZipCode ?? "n/a")
            : null;
        var view = await svc.CreateOrderAsync(request.User, b.Items?.Select(i => new OrderLine(i.CatalogItemId, i.Quantity)).ToList(), ship, CancellationToken.None);
        return Results.Created($"/api/my-orders", view);
    }
}

public class PayBody : CardDetails
{
    /// <summary>Card details for a one-off payment (or put the card fields at the top level).</summary>
    public CardDetails? Card { get; set; }
    /// <summary>Pay with one of the shopper's saved cards instead.</summary>
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { set => PaymentMethodId ??= value; }
}
public record OrderCall<T>(string User, int OrderId, T Body);

/// <summary>Authorizes (holds) the order total on a card. Nothing is taken yet.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, OrderCall<PayBody>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, PayBody body, ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new OrderCall<PayBody>(Caller(user), orderId, body), svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderCall<PayBody> r, PaymentService svc)
    {
        var card = r.Body.Card ?? (r.Body.Present ? r.Body : null);
        return Results.Ok(await svc.PayAsync(r.User, r.OrderId, new PayInput(card, r.Body.PaymentMethodId), CancellationToken.None));
    }
}

/// <summary>Operator: marks the order fulfilled and captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, int, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int orderId, PaymentService svc) => await HandleAsync(orderId, svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PaymentService svc) =>
        Results.Ok(await svc.FulfilAsync(orderId, CancellationToken.None));
}

/// <summary>Operator: cancels before fulfilment; the hold is released.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, int, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int orderId, PaymentService svc) => await HandleAsync(orderId, svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PaymentService svc) =>
        Results.Ok(await svc.CancelAsync(orderId, CancellationToken.None));
}

public class RefundBody
{
    /// <summary>Caller-supplied idempotency key (or send the Idempotency-Key header).</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
    public string? Note { get; set; }
}
public class RefundResponse
{
    public string? RefundId { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public OrderView? Order { get; set; }
}

/// <summary>Refunds a fulfilled order (full or partial), idempotent per caller-supplied key.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, OrderCall<RefundBody>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, RefundBody? body, HttpRequest http, ClaimsPrincipal user, PaymentService svc) =>
            {
                body ??= new RefundBody();
                body.IdempotencyKey ??= http.Headers["Idempotency-Key"].FirstOrDefault();
                return await HandleAsync(new OrderCall<RefundBody>(Caller(user), orderId, body), svc);
            })
            .Produces<RefundResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderCall<RefundBody> r, PaymentService svc)
    {
        var (order, refund) = await svc.RefundAsync(r.User, r.OrderId, r.Body.IdempotencyKey ?? "", r.Body.Amount, r.Body.Note, CancellationToken.None);
        return Results.Ok(new RefundResponse
        {
            RefundId = refund.RefundId, OrderId = r.OrderId, Amount = refund.Amount, Status = refund.Status,
            IdempotencyKey = refund.CallerKey, PayPalFee = refund.PayPalFee, NetAmount = refund.NetAmount, Order = order
        });
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, string, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, PaymentService svc) => await HandleAsync(Caller(user), svc))
            .Produces<List<OrderView>>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string user, PaymentService svc) =>
        Results.Ok(await svc.MyOrdersAsync(user, CancellationToken.None));
}

public record ReconciliationQuery(string? From, string? To);

/// <summary>Operator: PayPal's transaction report for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationQuery, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (string? from, string? to, ReconciliationService svc, CancellationToken ct) =>
                await HandleAsync(new ReconciliationQuery(from, to), svc, ct))
            .Produces<ReconciliationResult>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(ReconciliationQuery q, ReconciliationService svc) => HandleAsync(q, svc, CancellationToken.None);

    public async Task<IResult> HandleAsync(ReconciliationQuery q, ReconciliationService svc, CancellationToken ct)
    {
        var from = Parse(q.From, "from");
        var to = Parse(q.To, "to");
        return Results.Ok(await svc.RunAsync(from, to, ct));
    }

    private static DateTimeOffset Parse(string? s, string name)
    {
        // an unencoded '+' in an offset arrives as a space
        var v = (s ?? "").Trim().Replace(' ', '+');
        if (!DateTimeOffset.TryParse(v, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var d))
            throw PaymentException.Invalid($"'{name}' must be an ISO-8601 date-time.");
        return d;
    }
}
