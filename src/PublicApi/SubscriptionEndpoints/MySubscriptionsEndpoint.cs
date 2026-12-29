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
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriberResolver resolver, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(user, resolver, service, ct))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriberResolver resolver,
        ISubscriptionService service, CancellationToken ct)
    {
        var subscriber = await resolver.ResolveAsync(user);
        if (subscriber is null)
            return Results.Unauthorized();

        var response = new MySubscriptionsResponse(Guid.NewGuid());
        response.Subscriptions.AddRange(await service.ListMineAsync(subscriber, ct));
        response.Count = response.Subscriptions.Count;
        return Results.Ok(response);
    }
}
