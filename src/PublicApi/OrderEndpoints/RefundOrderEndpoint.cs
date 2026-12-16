using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Models;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest? request, HttpContext context, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var callerId = EndpointHelpers.GetCallerIdentity(context);
                var isAdmin = EndpointHelpers.IsAdministrator(context.User);
                var headerKey = EndpointHelpers.GetHeader(context, "Idempotency-Key")
                    ?? EndpointHelpers.GetHeader(context, "X-Idempotency-Key");
                var response = await paymentService.RefundOrderAsync(
                    callerId,
                    isAdmin,
                    orderId,
                    request,
                    headerKey,
                    cancellationToken);
                return Results.Ok(response);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }
}
