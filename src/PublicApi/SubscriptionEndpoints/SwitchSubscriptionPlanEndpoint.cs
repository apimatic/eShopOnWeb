using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the authenticated user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext http, SwitchPlanBody body, ISubscriptionService service) =>
            {
                var request = new SubscriptionRequest
                {
                    UserName = SubscriptionResults.UserName(http.User),
                    SubscriptionId = subscriptionId,
                    PlanHandle = body?.PlanHandle,
                };
                return await SubscriptionResults.Handle(http, () => HandleAsync(request, service, http.RequestAborted));
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var dto = await service.SwitchPlanAsync(request.UserName, request.SubscriptionId, request.PlanHandle ?? "", ct);
        return Results.Ok(new SubscriptionResultResponse(request.CorrelationId()) { Subscription = dto });
    }
}
