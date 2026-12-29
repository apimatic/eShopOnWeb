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
/// Cancels one of the authenticated user's subscriptions immediately
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, MaxioSubscriptionService service, System.Threading.CancellationToken ct) =>
            {
                var user = SubscriptionSupport.UserKey(principal);
                if (user is null) return Results.Unauthorized();
                return await SubscriptionSupport.Run(() =>
                    HandleAsync(new SubscriptionRequest { User = user, SubscriptionId = subscriptionId, RequestAborted = ct }, service));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, MaxioSubscriptionService service)
    {
        var sub = await service.CancelAsync(request.User, request.SubscriptionId!.Value, request.RequestAborted);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}
