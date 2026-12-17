using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, HttpContext context, IPaymentService paymentService) =>
            {
                var shopperId = PaymentApiHelpers.GetCallerIdentity(context.User);
                await paymentService.DeletePaymentMethodAsync(shopperId, paymentMethodId, context.RequestAborted);
                return Results.Ok(new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["paymentMethodId"] = paymentMethodId,
                    ["id"] = paymentMethodId,
                    ["status"] = "Deleted"
                });
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
