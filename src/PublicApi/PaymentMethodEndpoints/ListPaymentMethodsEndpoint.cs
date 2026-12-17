using System.Collections.Generic;
using System.Linq;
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

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IPaymentService paymentService) =>
            {
                var shopperId = PaymentApiHelpers.GetCallerIdentity(context.User);
                var methods = await paymentService.GetPaymentMethodsAsync(shopperId, context.RequestAborted);
                var response = new Dictionary<string, object?>
                {
                    ["paymentMethods"] = methods.Select(PaymentApiHelpers.ToPaymentMethodResponse).ToList(),
                    ["cards"] = methods.Select(PaymentApiHelpers.ToPaymentMethodResponse).ToList()
                };
                return Results.Ok(response);
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
