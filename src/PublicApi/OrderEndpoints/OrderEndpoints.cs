using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

internal static class EndpointUser
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity always comes from the token, never from the request.</summary>
    public static string Id(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "The token carries no user name.");
}

public record PlaceOrderRequest(List<PlaceOrderItem>? Items, PlaceOrderAddress? ShipToAddress);
public record PayOrderRequest(CardInput? Card, string? PaymentMethodId);
public record RefundOrderRequest(string? IdempotencyKey, decimal? Amount);

/// <summary>Places an order from catalog items (awaiting payment).</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = EndpointUser.Shopper)] async (PlaceOrderRequest request, ClaimsPrincipal user, OrderPlacementService orders, PaymentService payments, PayPalSettings settings, CancellationToken ct) =>
            {
                var order = await orders.PlaceAsync(EndpointUser.Id(user), request.Items, request.ShipToAddress, ct);
                var view = await payments.ViewAsync(order.Id, EndpointUser.Id(user), ct);
                return Results.Created($"api/my-orders", view);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total on a one-off card or one of the caller's saved cards.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = EndpointUser.Shopper)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.PayAsync(orderId, EndpointUser.Id(user), request.Card, request.PaymentMethodId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled, which captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointUser.Shopper)] async (int orderId, PaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.FulfilAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels an order before fulfilment, releasing any held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointUser.Shopper)] async (int orderId, PaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.CancelAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Refunds a fulfilled order, in full or in part, under a caller supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = EndpointUser.Shopper)] async (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var outcome = await payments.RefundAsync(orderId, EndpointUser.Id(user), request.IdempotencyKey, request.Amount, ct);
                return Results.Ok(new { refundId = outcome.RefundId, status = outcome.Status, amount = outcome.Amount, order = outcome.Order });
            })
            .WithTags("OrderEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = EndpointUser.Shopper)] async (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.MyOrdersAsync(EndpointUser.Id(user), ct)))
            .Produces<IReadOnlyList<OrderView>>()
            .WithTags("OrderEndpoints");
    }
}
