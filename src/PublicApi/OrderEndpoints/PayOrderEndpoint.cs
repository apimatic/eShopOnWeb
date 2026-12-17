using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var shopperId = UserIdentity.RequireShopper(httpContext.User);
                var paymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId ?? request.SavedCardId;

                CardDetailsInput? card = null;
                if (request.Card != null)
                {
                    card = request.Card.ToInput();
                }
                else if (request.HasCardData())
                {
                    card = request.ToInput();
                }

                var input = new PayOrderInput
                {
                    PaymentMethodId = paymentMethodId,
                    Card = card
                };

                var order = await service.PayOrderAsync(shopperId, orderId, input, cancellationToken);
                return Results.Ok(order);
            })
            .Produces<OrderDto>()
            .WithTags("OrderEndpoints");
    }
}

