using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio.Endpoints;

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointResults.ExecuteAsync(ct, async token =>
                {
                    var username = MaxioEndpointResults.RequireUsername(user);
                    if (string.IsNullOrWhiteSpace(date))
                    {
                        throw new MaxioOperationException(400, "date is required in YYYY-MM-DD format.");
                    }

                    var usage = await billing.GetUsageAsync(username, subscriptionId, date, token);
                    return Results.Ok(usage);
                }))
            .Produces<UsageDayResult>()
            .WithTags("SubscriptionEndpoints");
    }
}
