using System;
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
/// Cancels one of the calling user's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.Run(user, async identity =>
            {
                var sub = await service.CancelAsync(identity, subscriptionId, ct);
                return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = sub });
            }))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
