using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscriptionRequest { UserName = SubscriptionIdentity.Require(user), SubscriptionId = subscriptionId }, service, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        await HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var view = await service.CancelAsync(request.UserName, request.SubscriptionId, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId(), view));
    }
}
