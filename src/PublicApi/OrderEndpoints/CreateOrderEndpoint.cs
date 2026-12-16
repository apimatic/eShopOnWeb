using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint
{
    private readonly IPaymentService _paymentService;

    public CreateOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext context) =>
            {
                var buyerId = context.User.GetShopperId();
                var result = await _paymentService.CreateOrderAsync(
                    buyerId,
                    request.ResolveItems(),
                    request.ResolveAddress(),
                    context.RequestAborted);
                return Results.Created($"api/orders/{result.OrderId}", OrderResponse.From(result, request.CorrelationId()));
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }
}
