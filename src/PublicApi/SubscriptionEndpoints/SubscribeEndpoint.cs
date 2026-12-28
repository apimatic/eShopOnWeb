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
/// Subscribes the caller to a plan. Repeating the request (double click, retry) returns the same subscription.
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal user, ISubscriptionService service,
                UserManager<ApplicationUser> userManager, CancellationToken ct) =>
                await HandleAsync(request, user, service, userManager, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(PlanHandleRequest request, ClaimsPrincipal user,
        ISubscriptionService service, UserManager<ApplicationUser> userManager, CancellationToken ct)
    {
        var userName = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.BadRequest(new { message = "planHandle is required." });

        // The token carries only the user name; the e-mail for the billing customer comes from the identity store.
        var email = (await userManager.FindByNameAsync(userName))?.Email;

        var subscription = await service.SubscribeAsync(userName, email, request.PlanHandle.Trim(), ct);
        var response = new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription };
        return Results.Ok(response);
    }
}
