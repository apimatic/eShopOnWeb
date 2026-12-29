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
/// Subscribes the calling user to a plan (repeat requests return the existing subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.RunAsync(async () =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (userName is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return SubscriptionEndpointSupport.Error(400, "planHandle is required.");

                var result = await service.SubscribeAsync(userName, request.PlanHandle.Trim(), ct);
                var response = new SubscriptionActionResponse(request.CorrelationId())
                {
                    Subscription = result.Subscription,
                    AlreadyApplied = result.AlreadyApplied
                };
                return result.AlreadyApplied
                    ? Results.Ok(response)
                    : Results.Created($"api/my-subscriptions", response);
            }))
            .Produces<SubscriptionActionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
