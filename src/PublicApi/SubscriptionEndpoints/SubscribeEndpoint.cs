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
/// Subscribes the calling user to a plan. Repeating the request returns the same active subscription.
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct)
                => await HandleAsync(request, principal, service, users, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static Task<IResult> HandleAsync(SubscribeRequest? request, ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
        SubscriptionEndpointSupport.Guard(async () =>
        {
            if (string.IsNullOrWhiteSpace(request?.PlanHandle))
                return SubscriptionEndpointSupport.Problem(400, "planHandle is required.");
            var user = await SubscriptionEndpointSupport.ResolveAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            var sub = await service.SubscribeAsync(user, request!.PlanHandle!.Trim(), ct);
            return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub });
        });
}
