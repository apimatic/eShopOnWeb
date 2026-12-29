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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                MaxioSubscriptionService service, CancellationToken ct) =>
            {
                var who = await SubscriberResolver.ResolveAsync(user, users);
                var (sub, already) = await service.SwitchAsync(who, subscriptionId, request.PlanHandle, ct);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = already });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
