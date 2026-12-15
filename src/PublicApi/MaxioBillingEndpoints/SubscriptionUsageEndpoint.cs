using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

/// <summary>
/// Show the signed-in shopper's metered usage for one day.
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, int, string, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, string date, MaxioBillingService billing) =>
                    await HandleAsync(subscriptionId, date, billing))
            .Produces<UsageDayDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, string date, MaxioBillingService billing)
    {
        var usage = await billing.GetUsageAsync(subscriptionId, date, billing.RequestAborted);
        return Results.Ok(usage);
    }
}
