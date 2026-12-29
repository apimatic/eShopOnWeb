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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record PlaceOrderItemDto(int CatalogItemId, int Quantity);
public record ShipToDto(string Street, string City, string? State, string Country, string ZipCode);
public record PlaceOrderRequest(List<PlaceOrderItemDto>? Items, ShipToDto? ShipTo);
public record PayOrderRequest(CardDto? Card, int? PaymentMethodId);
public record RefundOrderRequest(string? IdempotencyKey, decimal? Amount, string? Reason);

/// <summary>POST /api/orders: place an order from catalog items (state: awaiting payment).</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (PlaceOrderRequest request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var items = (request.Items ?? new()).Select(i => new PlaceOrderItem(i.CatalogItemId, i.Quantity)).ToList();
                var ship = request.ShipTo is null ? null : new ShipToDetails(request.ShipTo.Street, request.ShipTo.City, request.ShipTo.State, request.ShipTo.Country, request.ShipTo.ZipCode);
                return Results.Ok(await payments.PlaceOrderAsync(PaymentEndpointAuth.Caller(user), items, ship!, ct));
            })
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
}

/// <summary>POST /api/orders/{orderId}/pay: authorize (hold) the order total; nothing is captured yet.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.PayAsync(PaymentEndpointAuth.Caller(user), orderId, request.Card?.ToDetails(), request.PaymentMethodId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
}

/// <summary>POST /api/orders/{orderId}/fulfil (administrators): capture the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = PaymentEndpointAuth.Admins, AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.FulfilAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
}

/// <summary>POST /api/orders/{orderId}/cancel (administrators): cancel before fulfilment and release the hold.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = PaymentEndpointAuth.Admins, AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.CancelAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
}

/// <summary>POST /api/orders/{orderId}/refunds: refund a captured payment, fully or partly, under an idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, RefundOrderRequest request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.RefundAsync(PaymentEndpointAuth.Caller(user), orderId, request.IdempotencyKey ?? "", request.Amount, request.Reason, ct)))
            .Produces<RefundView>()
            .WithTags("OrderPaymentEndpoints");
}

/// <summary>GET /api/my-orders: the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(new { orders = await payments.GetMyOrdersAsync(PaymentEndpointAuth.Caller(user), ct) }))
            .WithTags("OrderPaymentEndpoints");
}

/// <summary>GET /api/reconciliation?from&amp;to (administrators): PayPal's transactions lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentEndpointAuth.Admins, AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (DateTimeOffset from, DateTimeOffset to, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.ReconcileAsync(from, to, ct)))
            .Produces<ReconciliationReport>()
            .WithTags("OrderPaymentEndpoints");
}
