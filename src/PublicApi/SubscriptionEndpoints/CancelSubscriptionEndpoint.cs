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
/// Cancels one of the calling user's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.RunAsync(async () =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (userName is null) return Results.Unauthorized();

                var result = await service.CancelAsync(userName, subscriptionId, ct);
                return Results.Ok(new SubscriptionActionResponse(System.Guid.NewGuid())
                {
                    Subscription = result.Subscription,
                    AlreadyApplied = result.AlreadyApplied
                });
            }))
            .Produces<SubscriptionActionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
