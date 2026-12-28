using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the authenticated shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointResults.RunAsync(async () =>
        {
            var sub = await service.SwitchPlanAsync(user, subscriptionId, request.PlanHandle, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
