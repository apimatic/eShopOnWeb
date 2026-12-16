using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, string, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, PaymentService paymentService) =>
            {
                var identity = httpContext.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(identity, paymentService);
            })
            .Produces<PaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(string ownerId, PaymentService paymentService)
    {
        var response = await paymentService.GetPaymentMethodsAsync(ownerId, System.Threading.CancellationToken.None);
        return Results.Ok(response);
    }
}
