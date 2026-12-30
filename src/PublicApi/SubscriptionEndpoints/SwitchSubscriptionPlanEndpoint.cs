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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long subscriptionId, SwitchPlanRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> users, MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request ?? new SwitchPlanRequest(), user, users, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(long subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user,
        UserManager<ApplicationUser> users, MaxioSubscriptionService service, CancellationToken ct)
    {
        var shopper = await SubscriptionEndpointSupport.ResolveShopper(user, users);
        if (shopper is null) return Results.Unauthorized();
        try
        {
            var sub = await service.SwitchAsync(shopper, subscriptionId, request.PlanHandle, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (SubscriptionException ex) { return SubscriptionEndpointSupport.Fail(ex); }
    }
}
