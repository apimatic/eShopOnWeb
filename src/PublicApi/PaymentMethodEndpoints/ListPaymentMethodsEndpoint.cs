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

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, PaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await EndpointResults.ExecuteAsync(async () =>
                {
                    var buyerId = EndpointHelpers.GetBuyerId(httpContext);
                    var methods = await paymentService.GetPaymentMethodsAsync(buyerId, cancellationToken);
                    return Results.Ok(new ListPaymentMethodsResponse { PaymentMethods = methods });
                });
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethods");
    }
}
