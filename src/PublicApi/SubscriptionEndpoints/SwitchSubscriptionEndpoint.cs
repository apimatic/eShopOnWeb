using System.Security.Claims;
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
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionBody body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SwitchSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    PlanHandle = body.PlanHandle,
                    UserName = user.Identity?.Name ?? "",
                    Cancellation = ct
                }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service)
    {
        var subscription = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle ?? "", request.Cancellation);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId(), subscription));
    }
}
