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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchPlanRequest, ISubscriptionService>
{
    private ClaimsPrincipal _user = new();

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, ClaimsPrincipal user, ISubscriptionService service,
                ILogger<SwitchSubscriptionPlanEndpoint> logger, CancellationToken ct) =>
            {
                var request = new SwitchPlanRequest { SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle };
                return await SubscriptionEndpointHelper.RunAsync(logger, async () =>
                {
                    var (sub, again) = await service.SwitchAsync(user, subscriptionId, request.PlanHandle, ct);
                    return Results.Ok(new SubscriptionResultResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = again });
                });
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchPlanRequest request, ISubscriptionService service)
    {
        var (sub, again) = await service.SwitchAsync(_user, request.SubscriptionId, request.PlanHandle, CancellationToken.None);
        return Results.Ok(new SubscriptionResultResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = again });
    }
}
