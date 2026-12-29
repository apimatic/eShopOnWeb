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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriberResolver resolver, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(subscriptionId, request, user, resolver, service, ct))
            .Produces<SubscriptionActionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user,
        ISubscriberResolver resolver, ISubscriptionService service, CancellationToken ct)
    {
        var subscriber = await resolver.ResolveAsync(user);
        if (subscriber is null)
            return Results.Unauthorized();

        var response = new SubscriptionActionResponse(request.CorrelationId())
        {
            Subscription = await service.SwitchAsync(subscriber, subscriptionId, request.PlanHandle ?? "", ct)
        };
        return Results.Ok(response);
    }
}
