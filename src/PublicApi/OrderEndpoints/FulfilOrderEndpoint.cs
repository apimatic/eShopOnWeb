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
/// Operator: marks the order fulfilled and captures the held money (renewing a stale authorization first).
/// The response shows PayPal's captured amount, fee and net proceeds.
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
            (int orderId, OrderPaymentService orders, HttpContext context) =>
            {
                return await HandleAsync(new OrderActionRequest(orderId, context.RequestAborted), orders);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, OrderPaymentService orders)
    {
        var order = await orders.FulfilAsync(request.OrderId, request.CancellationToken);
        return Results.Ok(new OrderResponse(request.CorrelationId(), OrderDto.From(order, _gateway.Currency)));
    }
}
