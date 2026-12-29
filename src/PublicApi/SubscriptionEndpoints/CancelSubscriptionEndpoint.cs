using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Cancels one of the caller's subscriptions immediately</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, IMaxioSubscriptionGateway gateway) =>
            {
                var correlation = System.Guid.NewGuid();
                var outcome = await gateway.CancelAsync(SubscriptionEndpointSupport.UserName(user), subscriptionId, correlation.ToString());
                return Results.Ok(new SubscriptionResponse(correlation) { Subscription = outcome.Subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }
}
