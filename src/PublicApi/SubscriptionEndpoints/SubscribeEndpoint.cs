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

/// <summary>Subscribes the caller to a plan. Optional Idempotency-Key header: the same key is the same request.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscribeRequest request, ISubscriptionService service,
             [FromHeader(Name = SubscriptionEndpointHelpers.IdempotencyHeader)] string? idempotencyKey, CancellationToken ct) =>
                await SubscriptionEndpointHelpers.RunAsync(user, async name =>
                    Results.Ok(await service.SubscribeAsync(name, request.PlanHandle, idempotencyKey, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}
