using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the authenticated user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanBody body, ClaimsPrincipal principal, MaxioSubscriptionService service, System.Threading.CancellationToken ct) =>
            {
                var user = SubscriptionSupport.UserKey(principal);
                if (user is null) return Results.Unauthorized();
                return await SubscriptionSupport.Run(() =>
                    HandleAsync(new SubscriptionRequest { User = user, SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle, RequestAborted = ct }, service));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, MaxioSubscriptionService service)
    {
        var sub = await service.SwitchAsync(request.User, request.SubscriptionId!.Value, request.PlanHandle ?? string.Empty, request.RequestAborted);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}
