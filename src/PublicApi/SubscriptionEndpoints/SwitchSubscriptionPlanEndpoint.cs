using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(subscriptionId, request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, PlanHandleRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var plan = SubscriptionEndpointBase.RequirePlan(request);
        var sub = await service.SwitchPlanAsync(SubscriptionEndpointBase.UserName(user), subscriptionId, plan, ct);
        return Results.Ok(new SubscriptionResponse(request?.CorrelationId() ?? default) { Subscription = sub });
    }
}
