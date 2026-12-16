using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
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
                request.BuyerId = PaymentInputParser.GetBuyerId(httpContext.User);
                request.IsAdmin = PaymentInputParser.IsAdministrator(httpContext.User);
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderResponseDto>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentService paymentService)
    {
        var order = await paymentService.CreateOrderAsync(request.BuyerId, request, default);
        return Results.Created($"api/orders/{order.OrderId}", order);
    }
}
