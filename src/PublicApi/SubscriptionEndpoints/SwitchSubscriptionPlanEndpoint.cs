using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SwitchPlanRequest request, ISubscriptionService service,
             [FromHeader(Name = SubscriptionEndpointHelpers.IdempotencyHeader)] string? idempotencyKey, CancellationToken ct) =>
                await SubscriptionEndpointHelpers.RunAsync(user, async name =>
                    Results.Ok(await service.SwitchPlanAsync(name, subscriptionId, request.PlanHandle, idempotencyKey, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}
