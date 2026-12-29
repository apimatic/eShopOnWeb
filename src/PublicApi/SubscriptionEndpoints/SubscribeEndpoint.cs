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
/// Subscribes the caller to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriberResolver resolver, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(request, user, resolver, service, ct))
            .Produces<SubscriptionActionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriberResolver resolver,
        ISubscriptionService service, CancellationToken ct)
    {
        var subscriber = await resolver.ResolveAsync(user);
        if (subscriber is null)
            return Results.Unauthorized();

        var response = new SubscriptionActionResponse(request.CorrelationId())
        {
            Subscription = await service.SubscribeAsync(subscriber, request.PlanHandle ?? "", ct)
        };
        return Results.Ok(response);
    }
}
