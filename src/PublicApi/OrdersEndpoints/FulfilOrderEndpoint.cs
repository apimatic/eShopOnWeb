using System;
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

public class FulfilOrderEndpoint : IEndpoint<IResult, int, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var result = await service.FulfilAsync(orderId, cancellationToken);
                return Results.Ok(result);
            })
            .Produces<OrderResponse>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(int request, OrderPaymentService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
