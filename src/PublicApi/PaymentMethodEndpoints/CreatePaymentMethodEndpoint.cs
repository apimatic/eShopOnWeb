using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IPaymentService paymentService) =>
            {
                var shopperId = PaymentApiHelpers.GetCallerIdentity(context.User);
                var body = await PaymentApiHelpers.ReadJsonBodyAsync(context.Request, context.RequestAborted);
                var card = PaymentApiHelpers.ParseCard(body);
                if (card is null)
                {
                    throw new ApiException(400, "Card details are required.", "CARD_REQUIRED");
                }

                var result = await paymentService.SavePaymentMethodAsync(shopperId, card, context.RequestAborted);
                return Results.Created($"/api/payment-methods/{result.PaymentMethodId}", PaymentApiHelpers.ToPaymentMethodResponse(result));
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
