using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Operator action: fulfils the order and captures (takes) the held money. A stale hold is renewed first.
/// </summary>
public class FulfilOrderEndpoint : IEndpoint
{
    private readonly IPaymentGateway _gateway;

    public FulfilOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken ct) =>
            {
                return await HandleAsync(orderId, service, ct);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, OrderPaymentService service, CancellationToken ct)
    {
        var result = await service.FulfilAsync(orderId, ct);
        return Results.Ok(new OrderResponse
        {
            OrderId = result.Order.Id,
            Order = OrderMapping.ToDto(result.Order, result.Payment, _gateway.Currency),
        });
    }
}
