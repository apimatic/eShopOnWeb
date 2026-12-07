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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Shows the metered usage of one of the signed-in shopper subscriptions on a single day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, IMaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointSupport.RunAsync(async () =>
                {
                    var name = MaxioEndpointSupport.CallerName(user);
                    if (string.IsNullOrEmpty(name))
                        return MaxioEndpointSupport.Fail(401, "The token does not identify a user.");
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return MaxioEndpointSupport.Fail(400, "The date query parameter is required, as YYYY-MM-DD.");
                    return Results.Ok(await billing.GetUsageAsync(name, subscriptionId, day, ct));
                }))
            .Produces<DailyUsage>()
            .WithTags(MaxioEndpointSupport.Tag);
    }
}
