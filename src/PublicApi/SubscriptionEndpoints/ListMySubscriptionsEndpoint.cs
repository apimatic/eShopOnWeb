using System.Linq;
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
/// Lists the calling user's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionCall, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall
                {
                    UserName = SubscriptionEndpointSupport.UserName(http.User),
                    Cancellation = http.RequestAborted,
                }, service);
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionCall call, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var subs = await service.ListMineAsync(call.UserName, call.Cancellation);
            return Results.Ok(new ListSubscriptionsResponse(call.CorrelationId()) { Subscriptions = subs.ToList() });
        });
}
