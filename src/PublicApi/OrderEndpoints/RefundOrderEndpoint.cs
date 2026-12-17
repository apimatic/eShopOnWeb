using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundRequest request, HttpContext httpContext, PaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await EndpointResults.ExecuteAsync(async () =>
                {
                    var buyerId = EndpointHelpers.GetBuyerId(httpContext);
                    var isAdmin = EndpointHelpers.IsAdmin(httpContext);
                    var response = await paymentService.RefundOrderAsync(buyerId, isAdmin, orderId, request, cancellationToken);
                    return response.IdempotentReplay
                        ? Results.Ok(response)
                        : Results.Created($"api/orders/{orderId}/refunds", response);
                });
            })
            .Produces<RefundResponse>()
            .WithTags("Orders");
    }
}
