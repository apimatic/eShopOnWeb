using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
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
                var identity = httpContext.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity))
                {
                    return Results.Unauthorized();
                }

                request.CallerIdentity = identity;
                return await HandleAsync(request, paymentService);
            })
            .Produces<SavedPaymentMethodDto>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, PaymentService paymentService)
    {
        var dto = await paymentService.SavePaymentMethodAsync(
            request.CallerIdentity,
            request,
            System.Threading.CancellationToken.None);
        return Results.Created($"api/payment-methods/{dto.PaymentMethodId}", dto);
    }
}
