using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator action: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new OrderActionRequest(orderId), svc)))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService svc) =>
        Results.Ok(await svc.CancelAsync(request.OrderId));
}
