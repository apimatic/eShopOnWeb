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

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var result = await service.CreateOrderAsync(user.GetBuyerId(), request, cancellationToken);
                return Results.Created($"api/orders/{result.OrderId}", result);
            })
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(CreateOrderRequest request, OrderPaymentService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
