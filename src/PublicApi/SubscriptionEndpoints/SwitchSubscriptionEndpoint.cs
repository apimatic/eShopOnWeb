using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Move one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, HttpContext context, ISubscriptionService service)
                => await HandleAsync(subscriptionId, request, context, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionRequest request, HttpContext context, ISubscriptionService service)
    {
        var plan = SubscriptionEndpointHelpers.RequirePlan(request.PlanHandle);
        var key = SubscriptionEndpointHelpers.IdempotencyKey(context);
        var user = SubscriptionEndpointHelpers.UserName(context);
        return Results.Ok(await service.SwitchAsync(user, subscriptionId, plan, key, context.RequestAborted));
    }
}
