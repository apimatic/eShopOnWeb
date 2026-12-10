using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public sealed record PlaceOrderItem(int CatalogItemId, int Quantity);
public sealed record PlaceOrderRequest(List<PlaceOrderItem>? Items, OrderAddressInput? ShipToAddress);

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentAuth.Scheme)] async (PlaceOrderRequest request, ClaimsPrincipal user,
                OrderPaymentService service, CancellationToken ct) =>
            {
                var lines = (request.Items ?? new()).ConvertAll(i => new OrderLineRequest(i.CatalogItemId, i.Quantity));
                var order = await service.PlaceAsync(user.Caller(), lines, request.ShipToAddress, ct);
                return Results.Created($"api/my-orders", order);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}

public sealed record PayOrderRequest(CardDetailsRequest? Card, string? PaymentMethodId);

/// <summary>Authorizes (holds) the order total, with one-off card details or one of the caller's saved cards.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = PaymentAuth.Scheme)] async (int orderId, PayOrderRequest request,
                ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                var card = request.Card?.ToInput();
                var order = await service.PayAsync(user.Caller(), orderId, card, request.PaymentMethodId, ct);
                return Results.Ok(order);
            })
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled, which captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = PaymentAuth.Admin, AuthenticationSchemes = PaymentAuth.Scheme)] async (int orderId,
                OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(await service.FulfilAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = PaymentAuth.Admin, AuthenticationSchemes = PaymentAuth.Scheme)] async (int orderId,
                OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(await service.CancelAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

public sealed record RefundOrderRequest(decimal? Amount, string? IdempotencyKey);

/// <summary>Refunds the captured payment of the caller's own order, in full or part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = PaymentAuth.Scheme)] async (int orderId, RefundOrderRequest? request,
                HttpContext http, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                // The key may also arrive as an Idempotency-Key header.
                var key = request?.IdempotencyKey;
                if (string.IsNullOrWhiteSpace(key)) key = http.Request.Headers["Idempotency-Key"].ToString();
                var outcome = await service.RefundAsync(user.Caller(), orderId, request?.Amount, key, ct);
                return Results.Ok(outcome);
            })
            .Produces<RefundOutcome>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentAuth.Scheme)] async (ClaimsPrincipal user,
                OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(new { orders = await service.MyOrdersAsync(user.Caller(), ct) }))
            .WithTags("OrderEndpoints");
    }
}
