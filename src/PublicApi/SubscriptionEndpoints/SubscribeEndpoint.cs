using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one of GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribe the caller to a plan. Optional Idempotency-Key header: the same key is the same request.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, HttpContext context, ISubscriptionService service) => await HandleAsync(request, context, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionService service)
    {
        var plan = SubscriptionEndpointHelpers.RequirePlan(request.PlanHandle);
        var key = SubscriptionEndpointHelpers.IdempotencyKey(context);
        var user = SubscriptionEndpointHelpers.UserName(context);
        return Results.Ok(await service.SubscribeAsync(user, plan, key, context.RequestAborted));
    }
}
