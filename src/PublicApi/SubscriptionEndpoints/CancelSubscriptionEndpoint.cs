using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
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
            (int subscriptionId, ClaimsPrincipal user, ISubscriberResolver resolver, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(subscriptionId, user, resolver, service, ct))
            .Produces<SubscriptionActionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user,
        ISubscriberResolver resolver, ISubscriptionService service, CancellationToken ct)
    {
        var subscriber = await resolver.ResolveAsync(user);
        if (subscriber is null)
            return Results.Unauthorized();

        var response = new SubscriptionActionResponse(Guid.NewGuid())
        {
            Subscription = await service.CancelAsync(subscriber, subscriptionId, ct)
        };
        return Results.Ok(response);
    }
}
