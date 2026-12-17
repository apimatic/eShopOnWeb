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

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, SavedPaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedPaymentMethodService service, CancellationToken cancellationToken) =>
            {
                var result = await service.ListAsync(user.GetBuyerId(), cancellationToken);
                return Results.Ok(result);
            })
            .Produces<SavedPaymentMethodListResponse>()
            .WithTags("PaymentMethods");
    }

    public Task<IResult> HandleAsync(SavedPaymentMethodService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
