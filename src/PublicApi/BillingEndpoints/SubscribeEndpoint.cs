using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan without card details.
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, MaxioBillingService billing, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var handle = BillingEndpointHelpers.FirstNonEmpty(
                    request.PlanHandle,
                    request.Handle,
                    request.ProductHandle,
                    request.Plan);

                var result = await billing.SubscribeAsync(user, handle, cancellationToken);
                return Results.Created($"api/subscriptions/{result.Id}", result);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}
