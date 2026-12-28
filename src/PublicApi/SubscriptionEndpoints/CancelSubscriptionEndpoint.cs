using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the calling user's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:long}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long subscriptionId, ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct)
                => await HandleAsync(subscriptionId, principal, service, users, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static Task<IResult> HandleAsync(long subscriptionId, ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
        SubscriptionEndpointSupport.Guard(async () =>
        {
            var user = await SubscriptionEndpointSupport.ResolveAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            var sub = await service.CancelAsync(user, subscriptionId, ct);
            return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub });
        });
}
