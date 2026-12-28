using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http, CancellationToken ct) =>
                await SubscriptionEndpointHelper.Run(async () =>
                {
                    var (plans, complete) = await service.ListPlansAsync(http.RequestAborted);
                    var response = new SubscriptionPlansResponse(new System.Guid()) { Plans = plans, IsComplete = complete };
                    return Results.Ok(response);
                }))
            .Produces<SubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
