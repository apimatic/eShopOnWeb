using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext, PaymentService paymentService) =>
            {
                request.BuyerId = CallerIdentity.GetBuyerId(httpContext.User);
                return await HandleAsync(request, paymentService);
            })
            .Produces<SavePaymentMethodResponse>()
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, PaymentService paymentService)
    {
        var response = await paymentService.SavePaymentMethodAsync(request.BuyerId!, request, default);
        return Results.Created($"/api/payment-methods/{response.PaymentMethodId}", response);
    }
}
