using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling user to a plan (idempotent: repeating it returns the existing subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.Run(user, async identity =>
            {
                var sub = await service.SubscribeAsync(identity, request.PlanHandle ?? string.Empty, ct);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
            }))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
