using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, IMaxioSubscriptionGateway gateway) =>
            {
                var outcome = await gateway.SwitchAsync(SubscriptionEndpointSupport.UserName(user), subscriptionId, request.PlanHandle ?? string.Empty, request.CorrelationId().ToString());
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = outcome.Subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }
}
