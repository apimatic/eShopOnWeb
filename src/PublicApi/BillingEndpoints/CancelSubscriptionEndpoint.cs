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
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, int, HttpContext, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext http, MaxioBillingService billing) =>
            {
                return await HandleAsync(subscriptionId, http, billing);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, HttpContext http, MaxioBillingService billing)
    {
        var user = BillingHttp.Username(http);
        var dto = await billing.BoundedAsync(ct => billing.CancelAsync(subscriptionId, user, ct), http.RequestAborted);
        return Results.Ok(dto);
    }
}
