using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PlaceOrderRequest : BaseRequest
{
    public AddressInput? ShipToAddress { get; set; }
    public List<OrderLineInput>? Items { get; set; }
}

public class PayOrderRequest : CardPayload
{
    /// <summary>Card details for a one-off payment (or put the same fields at the top level).</summary>
    public CardPayload? Card { get; set; }
    /// <summary>A saved card of the caller's, instead of card details.</summary>
    public string? PaymentMethodId { get; set; }
}

public class RefundOrderRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Note { get; set; }
}

internal static class CallerIdentity
{
    public static string BuyerId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentException(401, "UNAUTHENTICATED", "The token carries no user name.");
}

/// <summary>Places an order (awaiting payment) from catalog item ids and quantities</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
            {
                var view = await orders.PlaceOrderAsync(CallerIdentity.BuyerId(user), request.ShipToAddress, request.Items, ct);
                return Results.Created($"api/my-orders", view);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total with a one-off card or a saved card</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
            {
                var nested = request.Card ?? (request.HasAnyField ? request : null);
                var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
                if (hasSaved && nested is not null)
                    throw new PaymentException(400, "INVALID_PAYMENT_SOURCE", "Provide either card details or a paymentMethodId, not both.");
                var card = nested?.ToPayableCard();
                var view = await orders.PayAsync(CallerIdentity.BuyerId(user), orderId, card, hasSaved ? request.PaymentMethodId : null, ct);
                return Results.Ok(view);
            })
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled; the held money is captured</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService orders, CancellationToken ct) => Results.Ok(await orders.FulfilAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment; the held funds are released</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService orders, CancellationToken ct) => Results.Ok(await orders.CancelAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Refunds the captured payment in full or in part, under a caller-supplied idempotency key</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, [FromHeader(Name = "Idempotency-Key")] string? headerKey,
                ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
            {
                var outcome = await orders.RefundAsync(CallerIdentity.BuyerId(user), orderId, request.Amount,
                    string.IsNullOrWhiteSpace(request.IdempotencyKey) ? headerKey : request.IdempotencyKey, request.Note, ct);
                return Results.Ok(outcome);
            })
            .Produces<OrderPaymentService.RefundOutcome>()
            .WithTags("OrderEndpoints");
    }
}

/// <summary>The caller's orders with their payment state</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
                Results.Ok(await orders.MyOrdersAsync(CallerIdentity.BuyerId(user), ct)))
            .Produces<List<OrderView>>()
            .WithTags("OrderEndpoints");
    }
}
