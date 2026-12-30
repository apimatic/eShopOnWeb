using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service, System.Threading.CancellationToken ct) =>
            {
                var user = await SubscriptionCaller.ResolveAsync(principal, users);
                if (user is null) return Results.Unauthorized();
                return await HandleAsync(new SubscriptionRequest { User = user, SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle, Cancellation = ct }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service)
    {
        var sub = await service.SwitchPlanAsync(request.User, request.SubscriptionId, request.PlanHandle ?? "", request.Cancellation);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}
