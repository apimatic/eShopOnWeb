using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext, IPaymentService paymentService) =>
            {
                request.OrderId = orderId;
                request.CallerId = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderPaymentResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.CallerId))
        {
            return Results.Unauthorized();
        }

        var card = request.ResolveCard();
        var paymentMethodId = request.PaymentMethodId ?? request.SavedCardId;
        var order = await paymentService.PayOrderAsync(
            request.CallerId,
            request.OrderId,
            card,
            paymentMethodId);

        return Results.Ok(OrderResponseMapper.ToPaymentResponse(order));
    }
}
