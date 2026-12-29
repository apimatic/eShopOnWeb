using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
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

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public ShipToAddressRequest? ShipToAddress { get; set; }
    [JsonIgnore] public string BuyerId { get; set; } = string.Empty;
}

public class OrderResponse : BaseResponse
{
    public OrderResponse() { }
    public OrderResponse(System.Guid correlationId) : base(correlationId) { }
    public int OrderId { get; set; }
    public OrderView? Order { get; set; }
}

/// <summary>Places an order from catalog items for the signed-in shopper; it starts awaiting payment.</summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentOrderService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, PaymentOrderService service) =>
            {
                request.BuyerId = user.BuyerId();
                return await HandleAsync(request, service);
            })
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentOrderService service)
    {
        var a = request.ShipToAddress;
        var order = await service.CreateAsync(request.BuyerId,
            request.Items?.Select(i => new OrderLine(i.CatalogItemId, i.Quantity)).ToList(),
            a is null ? null : new ShippingAddress(a.Street ?? "", a.City ?? "", a.State, a.Country ?? "", a.ZipCode ?? ""),
            CancellationToken.None);
        return Results.Created($"api/my-orders", new OrderResponse { OrderId = order.OrderId, Order = order });
    }
}

public class PayOrderRequest : BaseRequest
{
    /// <summary>Card details for a one-off payment (never stored).</summary>
    public PaymentCard? Card { get; set; }
    /// <summary>Alternatively, one of the shopper's saved cards.</summary>
    public System.Guid? PaymentMethodId { get; set; }
    [JsonIgnore] public int OrderId { get; set; }
    [JsonIgnore] public string BuyerId { get; set; } = string.Empty;
}

/// <summary>Authorizes (holds) the order total; nothing is captured until the order is fulfilled.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService service, HttpContext http) =>
            {
                request.OrderId = orderId;
                request.BuyerId = user.BuyerId();
                return await HandleAsync(request, service);
            })
            .Produces<OrderResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService service)
    {
        var order = await service.PayAsync(request.BuyerId, request.OrderId,
            new PayCommand { Card = request.Card, PaymentMethodId = request.PaymentMethodId }, CancellationToken.None);
        return Results.Ok(new OrderResponse(request.CorrelationId()) { OrderId = order.OrderId, Order = order });
    }
}

public class OrderActionRequest : BaseRequest
{
    public OrderActionRequest(int orderId) => OrderId = orderId;
    public int OrderId { get; }
}

/// <summary>Operator: marks the order fulfilled, which is when the held money is actually captured.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService service) => await HandleAsync(new OrderActionRequest(orderId), service))
            .Produces<OrderResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService service)
    {
        var order = await service.FulfilAsync(request.OrderId, CancellationToken.None);
        return Results.Ok(new OrderResponse(request.CorrelationId()) { OrderId = order.OrderId, Order = order });
    }
}

/// <summary>Operator: cancels before fulfilment; the shopper's held funds are released.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService service) => await HandleAsync(new OrderActionRequest(orderId), service))
            .Produces<OrderResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService service)
    {
        var order = await service.CancelAsync(request.OrderId, CancellationToken.None);
        return Results.Ok(new OrderResponse(request.CorrelationId()) { OrderId = order.OrderId, Order = order });
    }
}

public class RefundOrderRequest : BaseRequest
{
    /// <summary>Amount to refund; omit for everything still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied; repeating a request under the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    [JsonIgnore] public int OrderId { get; set; }
    [JsonIgnore] public string BuyerId { get; set; } = string.Empty;
}

public class RefundResponse : BaseResponse
{
    public RefundResponse() { }
    public RefundResponse(System.Guid correlationId) : base(correlationId) { }
    public string? RefundId { get; set; }
    public int OrderId { get; set; }
    public RefundView? Refund { get; set; }
    public OrderView? Order { get; set; }
}

/// <summary>Refunds a fulfilled order, in full or in part, never beyond what was captured.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService service) =>
            {
                request.OrderId = orderId;
                request.BuyerId = user.BuyerId();
                return await HandleAsync(request, service);
            })
            .Produces<RefundResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService service)
    {
        var (order, refund) = await service.RefundAsync(request.BuyerId, request.OrderId, request.Amount, request.IdempotencyKey, CancellationToken.None);
        return Results.Ok(new RefundResponse(request.CorrelationId()) { RefundId = refund.RefundId, OrderId = order.OrderId, Refund = refund, Order = order });
    }
}

public class MyOrdersRequest : BaseRequest
{
    public string BuyerId { get; set; } = string.Empty;
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse() { }
    public MyOrdersResponse(System.Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<OrderView> Orders { get; set; } = new List<OrderView>();
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService service) =>
                await HandleAsync(new MyOrdersRequest { BuyerId = user.BuyerId() }, service))
            .Produces<MyOrdersResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, PaymentService service) =>
        Results.Ok(new MyOrdersResponse { Orders = await service.MyOrdersAsync(request.BuyerId, CancellationToken.None) });
}
