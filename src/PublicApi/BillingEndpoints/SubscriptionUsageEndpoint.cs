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
/// Metered usage of a subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, int, string?, MaxioBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, [Microsoft.AspNetCore.Mvc.FromQuery] string? date, MaxioBilling b) =>
            {
                return await HandleAsync(subscriptionId, date, b);
            })
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, string? date, MaxioBilling b) =>
        b.RunAsync(async () =>
        {
            var result = await b.UsageAsync(subscriptionId, date);
            return Results.Ok(result);
        });
}
