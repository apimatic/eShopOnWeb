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
/// Shows the metered usage of a subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal principal, BillingService billing, HttpContext http) =>
            {
                var user = principal.Identity?.Name ?? throw new BillingException(401, "The token carries no user name.");
                var result = await BillingService.Bounded(ct => billing.GetUsageAsync(subscriptionId, user, date, ct), http.RequestAborted, 90);
                return Results.Ok(result);
            })
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}
