using System.Linq;
using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, SavedPaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext, ClaimsPrincipal user, SavedPaymentMethodService service, CancellationToken cancellationToken) =>
            {
                var headerKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                var result = await service.SaveAsync(user.GetBuyerId(), request, headerKey, cancellationToken);
                return Results.Created($"api/payment-methods/{result.PaymentMethodId}", result);
            })
            .Produces<SavedPaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethods");
    }

    public Task<IResult> HandleAsync(SavePaymentMethodRequest request, SavedPaymentMethodService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
