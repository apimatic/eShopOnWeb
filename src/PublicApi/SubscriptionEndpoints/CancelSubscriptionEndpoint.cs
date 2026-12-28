using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancel one of the calling user's subscriptions immediately
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, CallerResolver resolver, ISubscriptionService service) =>
                await HandleAsync(subscriptionId, user, resolver, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, CallerResolver resolver, ISubscriptionService service) =>
        SubscriptionResults.Run(async () =>
        {
            var caller = await resolver.ResolveAsync(user);
            var subscription = await service.CancelAsync(caller, subscriptionId);
            return Results.Ok(new SubscriptionResponse { Subscription = subscription });
        });
}
