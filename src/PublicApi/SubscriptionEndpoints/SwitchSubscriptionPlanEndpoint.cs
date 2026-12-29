using System.Threading;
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
/// Moves one of the signed-in shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, System.Security.Claims.ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (userName is null) return SubscriptionEndpointSupport.Unauthenticated();
                return await HandleAsync(new SubscriptionRequest
                {
                    UserName = userName,
                    SubscriptionId = subscriptionId,
                    PlanHandle = body.PlanHandle
                }, service, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var subscription = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle ?? "", ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
    }
}
