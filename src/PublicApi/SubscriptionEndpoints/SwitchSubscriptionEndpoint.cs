using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                int subscriptionId, PlanHandleRequest request, ClaimsPrincipal principal,
                UserManager<ApplicationUser> users, ISubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointSupport.RunAsync(async () =>
                {
                    var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, users);
                    if (user is null) return Results.Unauthorized();
                    var subscription = await service.SwitchAsync(user, subscriptionId, request.PlanHandle ?? string.Empty, ct);
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
