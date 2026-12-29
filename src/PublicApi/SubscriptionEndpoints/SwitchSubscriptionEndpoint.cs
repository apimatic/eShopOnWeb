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
/// Moves one of the calling user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.Run(user, async identity =>
            {
                var sub = await service.SwitchAsync(identity, subscriptionId, request.PlanHandle ?? string.Empty, ct);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
            }))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
