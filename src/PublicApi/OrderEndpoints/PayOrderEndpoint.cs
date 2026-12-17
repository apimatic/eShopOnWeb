using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext context, IPaymentService paymentService) =>
            {
                var shopperId = PaymentApiHelpers.GetCallerIdentity(context.User);
                var body = await PaymentApiHelpers.ReadJsonBodyAsync(context.Request, context.RequestAborted);
                var card = PaymentApiHelpers.ParseCard(body);
                var paymentMethodId = PaymentApiHelpers.ParsePaymentMethodId(body);

                if (card is null && !paymentMethodId.HasValue)
                {
                    throw new ApplicationCore.Exceptions.ApiException(400,
                        "Provide either card details or a paymentMethodId for a saved card.",
                        "PAYMENT_SOURCE_REQUIRED");
                }

                var result = await paymentService.PayOrderAsync(shopperId, orderId, card, paymentMethodId, context.RequestAborted);
                return Results.Ok(PaymentApiHelpers.ToOrderResponse(result));
            })
            .WithTags("OrderEndpoints");
    }
}
