using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext, PaymentService paymentService) =>
            {
                var identity = httpContext.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity))
                {
                    return Results.Unauthorized();
                }

                request.OrderId = orderId;
                request.CallerIdentity = identity;
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderDto>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService paymentService)
    {
        var dto = await paymentService.PayOrderAsync(
            request.CallerIdentity,
            request.OrderId,
            request,
            System.Threading.CancellationToken.None);
        return Results.Ok(dto);
    }
}
