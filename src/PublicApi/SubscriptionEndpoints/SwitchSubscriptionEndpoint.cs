using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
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
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.RunAsync(async () =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (userName is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return SubscriptionEndpointSupport.Error(400, "planHandle is required.");

                var result = await service.SwitchAsync(userName, subscriptionId, request.PlanHandle.Trim(), ct);
                return Results.Ok(new SubscriptionActionResponse(request.CorrelationId())
                {
                    Subscription = result.Subscription,
                    AlreadyApplied = result.AlreadyApplied
                });
            }))
            .Produces<SubscriptionActionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
