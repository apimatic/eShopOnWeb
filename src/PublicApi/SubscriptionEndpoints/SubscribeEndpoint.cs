using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan (idempotent: a repeat returns the subscription already held)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService subscriptions, CancellationToken ct) =>
                await SubscriptionEndpointSupport.RunAsync(user,
                    async name => Results.Ok(await subscriptions.SubscribeAsync(name, request.PlanHandle, ct))))
           .Produces<SubscriptionDto>()
           .WithTags(SubscriptionEndpointSupport.Tag);
    }
}
