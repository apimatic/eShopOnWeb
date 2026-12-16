using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, IPaymentService paymentService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var userId = PaymentEndpointHelpers.GetUserId(httpContext);
                var input = new PayOrderInput
                {
                    PaymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId ?? request.SavedCardId ?? request.CardId,
                    Card = PaymentEndpointHelpers.ResolveCard(request)
                };
                var order = await paymentService.PayOrderAsync(userId, orderId, input, cancellationToken);
                return Results.Ok(PaymentEndpointHelpers.ToOrderDto(order));
            })
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }
}
