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

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, int, SavedPaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, SavedPaymentMethodService service, CancellationToken cancellationToken) =>
            {
                var result = await service.DeleteAsync(user.GetBuyerId(), paymentMethodId, cancellationToken);
                return Results.Ok(result);
            })
            .Produces<SavedPaymentMethodResponse>()
            .WithTags("PaymentMethods");
    }

    public Task<IResult> HandleAsync(int request, SavedPaymentMethodService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
