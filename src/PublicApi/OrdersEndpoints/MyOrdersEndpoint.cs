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

public class MyOrdersEndpoint : IEndpoint<IResult, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var result = await service.GetMyOrdersAsync(user.GetBuyerId(), cancellationToken);
                return Results.Ok(result);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(OrderPaymentService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
