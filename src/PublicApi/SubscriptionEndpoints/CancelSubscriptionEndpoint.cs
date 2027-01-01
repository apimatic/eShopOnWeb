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
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, System.Security.Claims.ClaimsPrincipal user, ISubscriptionService service) =>
            {
                return await HandleAsync(new SubscriptionRequest { User = user, SubscriptionId = subscriptionId }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var shopper = await service.ResolveShopperAsync(request.User);
            var subscription = await service.CancelAsync(shopper, request.SubscriptionId);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
        });
}
