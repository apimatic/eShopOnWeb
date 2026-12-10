using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderActionRequest : BaseRequest
{
    public OrderActionRequest(int orderId, CancellationToken cancellationToken)
    {
        OrderId = orderId;
        CancellationToken = cancellationToken;
    }

    public int OrderId { get; }
    public CancellationToken CancellationToken { get; }
}

/// <summary>
/// Operator: marks an order fulfilled, which is when the held funds are captured (a stale hold is renewed first).
/// The response shows what PayPal reported: captured amount, PayPal fee and net proceeds.
/// </summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public FulfilOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new OrderActionRequest(orderId, cancellationToken), service);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, OrderPaymentService service)
    {
        var order = await service.FulfilAsync(request.OrderId, request.CancellationToken);
        return Results.Ok(new OrderResponse(request.CorrelationId()) { OrderId = order.Id, Order = order.ToDto(_gateway.Currency) });
    }
}

/// <summary>
/// Operator: cancels an order before fulfilment, releasing (voiding) the shopper's held funds — no money moves.
/// </summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public CancelOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new OrderActionRequest(orderId, cancellationToken), service);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, OrderPaymentService service)
    {
        var order = await service.CancelAsync(request.OrderId, request.CancellationToken);
        return Results.Ok(new OrderResponse(request.CorrelationId()) { OrderId = order.Id, Order = order.ToDto(_gateway.Currency) });
    }
}
