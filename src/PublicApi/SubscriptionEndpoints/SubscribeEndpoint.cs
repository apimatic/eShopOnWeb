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
/// Subscribes the caller to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeBody body, System.Security.Claims.ClaimsPrincipal user, ISubscriptionService service) =>
            {
                return await HandleAsync(new SubscribeRequest { User = user, PlanHandle = body?.PlanHandle }, service);
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var shopper = await service.ResolveShopperAsync(request.User);
            var subscription = await service.SubscribeAsync(shopper, request.PlanHandle);
            return Results.Created($"api/my-subscriptions", new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
        });
}
