using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, HttpContext>
{
    private readonly PaymentService _paymentService;

    public CreateOrderEndpoint(PaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext httpContext) =>
            {
                return await HandleAsync(request, httpContext);
            })
            .Produces<OrderDto>(201)
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(CreateOrderRequest request, HttpContext httpContext)
    {
        return PaymentEndpointResults.RunAsync(async () =>
        {
            var buyerId = PaymentRequestMapper.GetBuyerId(httpContext);
            var input = PaymentRequestMapper.ToCreateOrderInput(request);
            var order = await _paymentService.CreateOrderAsync(buyerId, input, httpContext.RequestAborted);
            return Results.Created($"api/orders/{order.OrderId}", order);
        });
    }
}
