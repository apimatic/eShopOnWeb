using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the calling user to a plan (repeat-safe: a repeat returns the same subscription).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequestBody body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(body, user, service, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequestBody body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.RunAsync(user, async name =>
        {
            var result = await service.SubscribeAsync(name, body.PlanHandle ?? "", ct);
            return result.Created
                ? Results.Created($"api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        });
}
