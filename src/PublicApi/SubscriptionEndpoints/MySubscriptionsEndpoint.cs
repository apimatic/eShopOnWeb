using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointHelper.Run(async () =>
                {
                    var (subs, complete) = await service.ListMineAsync(SubscriptionEndpointHelper.UserName(http.User), http.RequestAborted);
                    return Results.Ok(new MySubscriptionsResponse(new System.Guid()) { Subscriptions = subs, IsComplete = complete });
                }))
            .Produces<MySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
