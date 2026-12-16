using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext httpContext, PaymentService paymentService) =>
            {
                var identity = httpContext.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity))
                {
                    return Results.Unauthorized();
                }

                request.CallerIdentity = identity;
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderDto>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentService paymentService)
    {
        var dto = await paymentService.CreateOrderAsync(
            request.CallerIdentity,
            request,
            System.Threading.CancellationToken.None);
        return Results.Created($"api/orders/{dto.OrderId}", dto);
    }
}
