using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record OrderActionRequest(string BuyerId, int OrderId);
public record PayOrderRequest(string BuyerId, int OrderId, PayOrderBody Body);
public record RefundOrderRequest(string BuyerId, int OrderId, string? Key, decimal? Amount);

/// <summary>Authorizes (holds) the order total on a card: one-off card details, or one of the shopper's saved cards.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentOrderService>
{
    private readonly IPaymentGateway _gateway;
    public PayOrderEndpoint(IPaymentGateway gateway) => _gateway = gateway;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderBody body, ClaimsPrincipal user, PaymentOrderService service) =>
                await HandleAsync(new PayOrderRequest(PaymentMapper.Buyer(user), orderId, body), service))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentOrderService service)
    {
        var command = new PayOrderCommand(request.Body.Card?.ToInput(), request.Body.PaymentMethodId);
        var order = await service.PayAsync(request.BuyerId, request.OrderId, command, default);
        return Results.Ok(PaymentMapper.ToDto(order, _gateway.Currency));
    }
}

/// <summary>Operator: marks the order fulfilled, which takes the money (captures the held authorization).</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentOrderService>
{
    private readonly IPaymentGateway _gateway;
    public FulfilOrderEndpoint(IPaymentGateway gateway) => _gateway = gateway;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, ClaimsPrincipal user, PaymentOrderService service) =>
                await HandleAsync(new OrderActionRequest(PaymentMapper.Buyer(user), orderId), service))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentOrderService service)
    {
        var order = await service.FulfilAsync(request.OrderId, default);
        return Results.Ok(PaymentMapper.ToDto(order, _gateway.Currency));
    }
}

/// <summary>Operator: cancels an order before fulfilment and releases any held funds.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentOrderService>
{
    private readonly IPaymentGateway _gateway;
    public CancelOrderEndpoint(IPaymentGateway gateway) => _gateway = gateway;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, ClaimsPrincipal user, PaymentOrderService service) =>
                await HandleAsync(new OrderActionRequest(PaymentMapper.Buyer(user), orderId), service))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentOrderService service)
    {
        var order = await service.CancelAsync(request.OrderId, default);
        return Results.Ok(PaymentMapper.ToDto(order, _gateway.Currency));
    }
}

/// <summary>Refunds a fulfilled order, in full or in part, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentOrderService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundBody? body, [FromHeader(Name = "Idempotency-Key")] string? headerKey, ClaimsPrincipal user, PaymentOrderService service) =>
                await HandleAsync(new RefundOrderRequest(PaymentMapper.Buyer(user), orderId,
                    string.IsNullOrWhiteSpace(headerKey) ? body?.IdempotencyKey : headerKey, body?.Amount), service))
            .Produces<RefundResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentOrderService service)
    {
        var (order, refund) = await service.RefundAsync(request.BuyerId, request.OrderId, request.Key ?? string.Empty, request.Amount, default);
        var p = order.Payment!;
        return Results.Ok(new RefundResponse(refund.PayPalRefundId, order.Id, refund.Amount, refund.Status, order.Status.ToString(),
            p.RefundedAmount(), p.RefundableAmount()));
    }
}

/// <summary>The signed-in shopper's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, string, PaymentOrderService>
{
    private readonly IPaymentGateway _gateway;
    public MyOrdersEndpoint(IPaymentGateway gateway) => _gateway = gateway;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentOrderService service) =>
                await HandleAsync(PaymentMapper.Buyer(user), service))
            .Produces<MyOrdersDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string buyerId, PaymentOrderService service)
    {
        var orders = await service.MyOrdersAsync(buyerId, default);
        return Results.Ok(new MyOrdersDto(orders.Select(o => PaymentMapper.ToDto(o, _gateway.Currency)).ToList()));
    }
}
