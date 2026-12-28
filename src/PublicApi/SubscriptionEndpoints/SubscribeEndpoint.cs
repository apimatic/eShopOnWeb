using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of one of the plans returned by GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the caller to a plan (idempotent: repeated requests converge on one subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointHelper.Run(async () =>
                {
                    var sub = await service.SubscribeAsync(SubscriptionEndpointHelper.UserName(http.User), request.PlanHandle ?? "", http.RequestAborted);
                    return Results.Ok(new SubscriptionResponseDto(request.CorrelationId()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponseDto>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
