using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Switches a subscription (including a cancelled one) to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingResults.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal principal, BillingService billing, CancellationToken ct) =>
                await BillingResults.Run(async () =>
                {
                    var refused = principal.Unauthenticated(out var user);
                    if (refused != null) return refused;
                    return Results.Ok(await billing.SwitchAsync(subscriptionId, user, request?.PlanHandle, ct));
                }))
           .WithTags("BillingEndpoints");
    }
}
