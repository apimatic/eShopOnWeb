using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Operator: cancels the order before fulfilment and voids its authorization, releasing the shopper's held
/// funds (no money moves).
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
            (int orderId, OrderPaymentService orders, HttpContext context) =>
            {
                return await HandleAsync(new OrderActionRequest(orderId, context.RequestAborted), orders);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, OrderPaymentService orders)
    {
        var order = await orders.CancelAsync(request.OrderId, request.CancellationToken);
        return Results.Ok(new OrderResponse(request.CorrelationId(), OrderDto.From(order, _gateway.Currency)));
    }
}
