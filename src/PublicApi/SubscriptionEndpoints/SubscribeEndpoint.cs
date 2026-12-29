using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the signed-in shopper to a plan (idempotent).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, MaxioSubscriptionService service, CancellationToken ct)
    {
        var outcome = await service.SubscribeAsync(user.Identity!.Name!, request.PlanHandle, ct);
        var response = new SubscriptionResponse(request.CorrelationId()) { Subscription = outcome.Subscription };
        return outcome.Created
            ? Results.Created($"api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
