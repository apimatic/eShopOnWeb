using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext, PaymentService paymentService) =>
            {
                request.BuyerId = PaymentInputParser.GetBuyerId(httpContext.User);
                request.IsAdmin = PaymentInputParser.IsAdministrator(httpContext.User);
                return await HandleAsync(orderId, request, paymentService);
            })
            .Produces<OrderResponseDto>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(PayOrderRequest request, PaymentService paymentService)
    {
        throw new System.InvalidOperationException("Use the order-scoped overload.");
    }

    public async Task<IResult> HandleAsync(int orderId, PayOrderRequest request, PaymentService paymentService)
    {
        var order = await paymentService.PayOrderAsync(request.BuyerId, orderId, request, default);
        return Results.Ok(order);
    }
}
