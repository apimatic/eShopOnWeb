using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions immediately
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                MaxioSubscriptionService service, CancellationToken ct) =>
            {
                var who = await SubscriberResolver.ResolveAsync(user, users);
                var (sub, already) = await service.CancelAsync(who, subscriptionId, ct);
                return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub, AlreadyApplied = already });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
