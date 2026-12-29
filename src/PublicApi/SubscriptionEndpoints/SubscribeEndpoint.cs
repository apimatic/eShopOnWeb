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
/// Subscribes the caller to a plan (idempotent: an existing live subscription on that plan is returned)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                MaxioSubscriptionService service, CancellationToken ct) =>
            {
                var who = await SubscriberResolver.ResolveAsync(user, users);
                var (sub, already) = await service.SubscribeAsync(who, request.PlanHandle, ct);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = already });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
