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
/// Switches one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var handle = BillingEndpointHelpers.FirstNonEmpty(
                    request.PlanHandle,
                    request.Handle,
                    request.ProductHandle,
                    request.Plan);

                return Results.Ok(await billing.SwitchPlanAsync(user, subscriptionId, handle, cancellationToken));
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}
