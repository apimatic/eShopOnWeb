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
/// Subscribes the caller to a plan (idempotent: a repeat returns the existing live subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(PlanHandleRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var plan = SubscriptionEndpointBase.RequirePlan(request, SubscriptionEndpointBase.DefaultPlanHandle);
        var sub = await service.SubscribeAsync(SubscriptionEndpointBase.UserName(user), plan, ct);
        return Results.Ok(new SubscriptionResponse(request?.CorrelationId() ?? default) { Subscription = sub });
    }
}
