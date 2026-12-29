using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>
/// Operator: cancels an order before fulfilment; the shopper's held funds are released
/// </summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService service) =>
            {
                return await HandleAsync(new OrderActionRequest { OrderId = orderId }, service);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService service)
    {
        return Results.Ok(await service.Cancel(request.OrderId, default));
    }
}
