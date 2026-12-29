using System;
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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record PlaceOrderRequest(string User, PlaceOrderBody Body, CancellationToken Ct);
public record PayOrderRequest(string User, int OrderId, PayBody Body, CancellationToken Ct);
public record OrderActionRequest(int OrderId, CancellationToken Ct);
public record RefundOrderRequest(string User, int OrderId, RefundBody Body, CancellationToken Ct);
public record MyOrdersRequest(string User, CancellationToken Ct);

/// <summary>Places an order from catalog items (state: awaiting payment).</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PlaceOrderBody body, OrderPaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PlaceOrderRequest(EndpointSupport.UserName(user), body, ct), svc))
            .Produces<OrderView>().WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest r, OrderPaymentService svc)
    {
        var view = await svc.PlaceOrder(r.User, r.Body, r.Ct);
        return Results.Created($"/api/my-orders", new { orderId = view.OrderId, order = view });
    }
}

/// <summary>Authorizes (holds) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int orderId, PayBody body, OrderPaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PayOrderRequest(EndpointSupport.UserName(user), orderId, body, ct), svc))
            .Produces<OrderView>().WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest r, OrderPaymentService svc)
    {
        var view = await svc.Pay(r.User, r.OrderId, r.Body, r.Ct);
        return Results.Ok(new { orderId = view.OrderId, status = view.Status, payment = view.Payment, order = view });
    }
}

/// <summary>Operator: takes the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService svc, CancellationToken ct) => await HandleAsync(new OrderActionRequest(orderId, ct), svc))
            .Produces<OrderView>().WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest r, OrderPaymentService svc)
    {
        var view = await svc.Fulfil(r.OrderId, r.Ct);
        return Results.Ok(new { orderId = view.OrderId, status = view.Status, payment = view.Payment, order = view });
    }
}

/// <summary>Operator: cancels before fulfilment and releases the hold.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService svc, CancellationToken ct) => await HandleAsync(new OrderActionRequest(orderId, ct), svc))
            .Produces<OrderView>().WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest r, OrderPaymentService svc)
    {
        var view = await svc.Cancel(r.OrderId, r.Ct);
        return Results.Ok(new { orderId = view.OrderId, status = view.Status, payment = view.Payment, order = view });
    }
}

/// <summary>Refunds a captured payment, fully or partly, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int orderId, RefundBody body, OrderPaymentService svc, CancellationToken ct) =>
                await HandleAsync(new RefundOrderRequest(EndpointSupport.UserName(user), orderId, body, ct), svc))
            .Produces<RefundResult>().WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest r, OrderPaymentService svc)
    {
        var result = await svc.Refund(r.User, r.OrderId, r.Body, r.Ct);
        return Results.Ok(result with { }); // body has top-level refundId
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService svc, CancellationToken ct) =>
                await HandleAsync(new MyOrdersRequest(EndpointSupport.UserName(user), ct), svc))
            .Produces<List<OrderView>>().WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest r, OrderPaymentService svc) =>
        Results.Ok(new { orders = await svc.MyOrders(r.User, r.Ct) });
}
