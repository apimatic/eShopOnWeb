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

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext, PaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await EndpointResults.ExecuteAsync(async () =>
                {
                    var buyerId = EndpointHelpers.GetBuyerId(httpContext);
                    var response = await paymentService.SavePaymentMethodAsync(buyerId, request, cancellationToken);
                    return Results.Created($"api/payment-methods/{response.PaymentMethodId}", response);
                });
            })
            .Produces<SavedPaymentMethodResponse>()
            .WithTags("PaymentMethods");
    }
}
