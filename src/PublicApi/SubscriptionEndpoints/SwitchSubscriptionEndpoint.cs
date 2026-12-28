using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointHelper.Run(async () =>
                {
                    var sub = await service.SwitchAsync(SubscriptionEndpointHelper.UserName(http.User), subscriptionId, request.PlanHandle ?? "", http.RequestAborted);
                    return Results.Ok(new SubscriptionResponseDto(request.CorrelationId()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponseDto>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
