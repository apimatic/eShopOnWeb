using System.Security.Claims;
using System.Threading;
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
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
                ISubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.ExecuteAsync(principal, userManager, async user =>
            {
                var sub = await service.CancelAsync(user, subscriptionId, ct);
                return Results.Ok(new SubscriptionResponse { Subscription = SubscriptionItem.From(sub) });
            }))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
