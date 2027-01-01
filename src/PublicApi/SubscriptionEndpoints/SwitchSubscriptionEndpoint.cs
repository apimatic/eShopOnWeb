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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SubscribeBody body, System.Security.Claims.ClaimsPrincipal user, ISubscriptionService service) =>
            {
                return await HandleAsync(new SubscriptionRequest { User = user, SubscriptionId = subscriptionId, PlanHandle = body?.PlanHandle }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var shopper = await service.ResolveShopperAsync(request.User);
            var subscription = await service.SwitchAsync(shopper, request.SubscriptionId, request.PlanHandle);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
        });
}
