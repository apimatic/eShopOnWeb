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
/// Moves one of the calling user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionCall, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ISubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall
                {
                    UserName = SubscriptionEndpointSupport.UserName(http.User),
                    SubscriptionId = subscriptionId,
                    PlanHandle = request.PlanHandle,
                    Cancellation = http.RequestAborted,
                }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionCall call, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var sub = await service.SwitchAsync(call.UserName, call.SubscriptionId, call.PlanHandle ?? "", call.Cancellation);
            return Results.Ok(new SubscriptionResponse(call.CorrelationId()) { Subscription = sub });
        });
}
