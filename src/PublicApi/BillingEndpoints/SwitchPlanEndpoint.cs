using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Switches a subscription to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal principal, BillingService billing, HttpContext http) =>
            {
                var user = principal.Identity?.Name ?? throw new BillingException(401, "The token carries no user name.");
                var result = await BillingService.Bounded(ct => billing.SwitchAsync(subscriptionId, user, request.PlanHandle, ct), http.RequestAborted);
                return Results.Ok(result);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}
