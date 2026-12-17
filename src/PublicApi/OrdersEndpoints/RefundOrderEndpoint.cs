using System.Linq;
using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext, ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var headerKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                var result = await service.RefundAsync(
                    user.GetBuyerId(),
                    orderId,
                    request,
                    headerKey,
                    cancellationToken);
                return Results.Ok(result);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(RefundOrderRequest request, OrderPaymentService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
