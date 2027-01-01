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

/// <summary>Cancels one of the caller's subscriptions immediately.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service,
             [FromHeader(Name = SubscriptionEndpointHelpers.IdempotencyHeader)] string? idempotencyKey, CancellationToken ct) =>
                await SubscriptionEndpointHelpers.RunAsync(user, async name =>
                    Results.Ok(await service.CancelAsync(name, subscriptionId, idempotencyKey, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}
