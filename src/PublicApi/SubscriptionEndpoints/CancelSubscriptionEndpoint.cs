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
/// Cancels one of the calling user's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionCall, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ISubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall
                {
                    UserName = SubscriptionEndpointSupport.UserName(http.User),
                    SubscriptionId = subscriptionId,
                    Cancellation = http.RequestAborted,
                }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionCall call, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var sub = await service.CancelAsync(call.UserName, call.SubscriptionId, call.Cancellation);
            return Results.Ok(new SubscriptionResponse(call.CorrelationId()) { Subscription = sub });
        });
}
