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
/// Metered usage of a subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, IBillingService billing, CancellationToken ct) =>
                await BillingEndpointSupport.AsShopperAsync(user, async caller => BillingEndpointSupport.TryParseDate(date, out var day) ? Results.Ok(await billing.GetUsageAsync(caller, subscriptionId, day, ct)) : BillingEndpointSupport.Problem(400, "date is required, as YYYY-MM-DD.")))
           .Produces<UsageResponse>()
           .WithTags("BillingEndpoints");
    }
}
