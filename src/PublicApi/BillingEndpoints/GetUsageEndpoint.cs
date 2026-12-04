using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Shows the caller's metered usage on one day
/// </summary>
public class GetUsageEndpoint : IEndpoint<IResult, int, string?, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, HttpContext http) =>
            {
                return await HandleAsync(subscriptionId, date, http);
            })
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, string? date, HttpContext http)
    {
        var billing = http.RequestServices.GetRequiredService<MaxioBillingService>();
        var user = BillingHttp.Username(http);
        return Results.Ok(await billing.BoundedAsync(ct => billing.GetUsageAsync(subscriptionId, user, date, ct), http.RequestAborted));
    }
}
