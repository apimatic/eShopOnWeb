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
/// Subscribes the calling user to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionCall, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall
                {
                    UserName = SubscriptionEndpointSupport.UserName(http.User),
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
            var sub = await service.SubscribeAsync(call.UserName, call.PlanHandle ?? "", call.Cancellation);
            return Results.Ok(new SubscriptionResponse(call.CorrelationId()) { Subscription = sub });
        });
}
