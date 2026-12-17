using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, HttpContext httpContext, PaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await EndpointResults.ExecuteAsync(async () =>
                {
                    var buyerId = EndpointHelpers.GetBuyerId(httpContext);
                    await paymentService.DeletePaymentMethodAsync(buyerId, paymentMethodId, cancellationToken);
                    return Results.NoContent();
                });
            })
            .Produces(204)
            .WithTags("PaymentMethods");
    }
}
