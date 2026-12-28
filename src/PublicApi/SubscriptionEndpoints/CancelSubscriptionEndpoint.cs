using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointHelper.Run(async () =>
                {
                    var sub = await service.CancelAsync(SubscriptionEndpointHelper.UserName(http.User), subscriptionId, http.RequestAborted);
                    return Results.Ok(new SubscriptionResponseDto(new System.Guid()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponseDto>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
