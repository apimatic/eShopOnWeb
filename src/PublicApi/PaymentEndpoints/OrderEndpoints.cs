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
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

// ---- DTOs --------------------------------------------------------------------------------------------------------

public class PlaceOrderRequest : BaseRequest
{
    public List<PlaceOrderLine>? Items { get; set; }
    /// <summary>Optional; a placeholder address is stored when absent.</summary>
    public ShipToDto? ShipToAddress { get; set; }
    internal string BuyerId { get; set; } = "";
}
public class PlaceOrderLine { public int CatalogItemId { get; set; } public int Quantity { get; set; } }
public class ShipToDto { public string? Street { get; set; } public string? City { get; set; } public string? State { get; set; } public string? Country { get; set; } public string? ZipCode { get; set; } }
public record PlaceOrderResponse(int OrderId, string State, string Currency, decimal Total);

public class PayOrderRequest : BaseRequest
{
    /// <summary>One-off card payment. Exactly one of Card / PaymentMethodId.</summary>
    public CardDto? Card { get; set; }
    /// <summary>A saved card (paymentMethodId from POST /api/payment-methods).</summary>
    public string? PaymentMethodId { get; set; }
    internal string BuyerId { get; set; } = "";
    internal int OrderId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    /// <summary>Caller-chosen key (1-64 chars). Repeating a request with the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
    internal string BuyerId { get; set; } = "";
    internal int OrderId { get; set; }
}
public record RefundResponse(string RefundId, string Status, decimal Amount, string IdempotencyKey, OrderPaymentView Order);

public class OrderIdRequest : BaseRequest { public int OrderId { get; init; } public string BuyerId { get; init; } = ""; }

// ---- endpoints ---------------------------------------------------------------------------------------------------

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Jwt)] async (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc) =>
            {
                return await Run(async () => { request.BuyerId = Buyer(user); return await HandleAsync(request, svc); });
            })
            .Produces<PlaceOrderResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService svc)
    {
        var lines = (request.Items ?? []).Select(i => new OrderLine(i.CatalogItemId, i.Quantity)).ToList();
        var ship = request.ShipToAddress is { } s ? new ShipToInput(s.Street, s.City, s.State, s.Country, s.ZipCode) : null;
        var id = await svc.PlaceOrderAsync(request.BuyerId, lines, ship, CancellationToken.None);
        var view = await svc.GetOrderAsync(request.BuyerId, id, CancellationToken.None);
        return Results.Created($"api/my-orders", new PlaceOrderResponse(id, view.State, view.Currency, view.Total));
    }
}

/// <summary>Authorizes (holds, does not capture) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService svc) =>
            {
                return await Run(async () => { request.BuyerId = Buyer(user); request.OrderId = orderId; return await HandleAsync(request, svc); });
            })
            .Produces<OrderPaymentView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService svc)
    {
        var card = request.Card?.ToInput();
        return Results.Ok(await svc.PayAsync(request.BuyerId, request.OrderId, new PayWith(card, request.PaymentMethodId), CancellationToken.None));
    }
}

/// <summary>Operator: marks the order fulfilled, which captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderIdRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Jwt)] async (int orderId, PaymentService svc) =>
                await Run(() => HandleAsync(new OrderIdRequest { OrderId = orderId }, svc)))
            .Produces<OrderPaymentView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderIdRequest request, PaymentService svc) =>
        Results.Ok(await svc.FulfilAsync(request.OrderId, CancellationToken.None));
}

/// <summary>Operator: cancels before fulfilment, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderIdRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Jwt)] async (int orderId, PaymentService svc) =>
                await Run(() => HandleAsync(new OrderIdRequest { OrderId = orderId }, svc)))
            .Produces<OrderPaymentView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderIdRequest request, PaymentService svc) =>
        Results.Ok(await svc.CancelAsync(request.OrderId, CancellationToken.None));
}

/// <summary>Refunds a captured payment, fully or partly, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService svc) =>
            {
                return await Run(async () => { request.BuyerId = Buyer(user); request.OrderId = orderId; return await HandleAsync(request, svc); });
            })
            .Produces<RefundResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService svc)
    {
        var (refund, order) = await svc.RefundAsync(request.BuyerId, request.OrderId, request.IdempotencyKey ?? "", request.Amount, CancellationToken.None);
        return Results.Created($"api/orders/{request.OrderId}/refunds/{refund.RefundId}",
            new RefundResponse(refund.RefundId, refund.Status, refund.Amount, refund.IdempotencyKey, order));
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await Run(async () => Results.Ok(await svc.MyOrdersAsync(Buyer(user), ct))))
            .Produces<IReadOnlyList<OrderPaymentView>>()
            .WithTags("PaymentEndpoints");
    }
}
