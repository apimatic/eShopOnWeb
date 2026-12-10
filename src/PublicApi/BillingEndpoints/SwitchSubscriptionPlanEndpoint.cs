using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Switch a subscription to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                await BillingEndpointSupport.AsShopperAsync(user, async caller => string.IsNullOrWhiteSpace(request?.PlanHandle) ? BillingEndpointSupport.Problem(400, "planHandle is required.") : Results.Ok(await billing.SwitchAsync(caller, subscriptionId, request.PlanHandle, ct))))
           .Produces<SubscriptionDto>()
           .WithTags("BillingEndpoints");
    }
}
