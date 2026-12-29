using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelMySubscriptionRequest, ISubscriptionService>
{
    private ClaimsPrincipal _user = new();

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service,
                ILogger<CancelSubscriptionEndpoint> logger, CancellationToken ct) =>
            {
                var request = new CancelMySubscriptionRequest { SubscriptionId = subscriptionId };
                return await SubscriptionEndpointHelper.RunAsync(logger, async () =>
                {
                    var (sub, again) = await service.CancelAsync(user, subscriptionId, ct);
                    return Results.Ok(new SubscriptionResultResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = again });
                });
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelMySubscriptionRequest request, ISubscriptionService service)
    {
        var (sub, again) = await service.CancelAsync(_user, request.SubscriptionId, CancellationToken.None);
        return Results.Ok(new SubscriptionResultResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = again });
    }
}
