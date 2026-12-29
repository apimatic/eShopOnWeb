using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan (idempotent per user and plan)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
                ISubscriptionService service, CancellationToken ct) =>
            {
                var caller = await SubscriptionCaller.ResolveAsync(principal, userManager);
                if (caller is null) return Results.Unauthorized();

                var info = await service.SubscribeAsync(caller, request.PlanHandle ?? "", ct);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = info });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
