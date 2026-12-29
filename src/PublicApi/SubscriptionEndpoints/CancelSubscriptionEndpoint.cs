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

/// <summary>
/// Cancels one of the signed-in shopper's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, System.Security.Claims.ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (userName is null) return SubscriptionEndpointSupport.Unauthenticated();
                return await HandleAsync(new SubscriptionRequest { UserName = userName, SubscriptionId = subscriptionId }, service, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var subscription = await service.CancelAsync(request.UserName, request.SubscriptionId, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
    }
}
