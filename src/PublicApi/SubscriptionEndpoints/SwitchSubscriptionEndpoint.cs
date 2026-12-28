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
/// Moves one of the calling user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:long}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long subscriptionId, SwitchSubscriptionRequest? request, ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct)
                => await HandleAsync(subscriptionId, request, principal, service, users, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static Task<IResult> HandleAsync(long subscriptionId, SwitchSubscriptionRequest? request, ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
        SubscriptionEndpointSupport.Guard(async () =>
        {
            if (string.IsNullOrWhiteSpace(request?.PlanHandle))
                return SubscriptionEndpointSupport.Problem(400, "planHandle is required.");
            var user = await SubscriptionEndpointSupport.ResolveAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            var sub = await service.SwitchAsync(user, subscriptionId, request!.PlanHandle!.Trim(), ct);
            return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub });
        });
}
