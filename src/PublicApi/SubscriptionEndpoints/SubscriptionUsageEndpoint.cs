using System;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shows the metered usage recorded on a subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal principal, MaxioBilling billing, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Run(async () =>
                {
                    var userName = BillingEndpointHelpers.UserName(principal);
                    if (string.IsNullOrEmpty(userName)) return BillingEndpointHelpers.Refuse(401, "The token carries no user name.");
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    {
                        return BillingEndpointHelpers.Refuse(400, "date is required, as YYYY-MM-DD.");
                    }
                    return Results.Ok(await billing.GetUsageAsync(userName, subscriptionId, day, ct));
                });
            })
            .Produces<UsageView>()
            .WithTags("SubscriptionEndpoints");
    }
}
