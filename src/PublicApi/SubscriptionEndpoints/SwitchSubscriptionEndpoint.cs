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

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? UserName { get; init; }
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, PlanHandleBody body, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new SwitchSubscriptionRequest
                {
                    UserName = user.Identity?.Name, SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle, Cancellation = ct
                }, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service) =>
        SubscriptionResults.RunAsync(async () =>
            Results.Ok(await service.SwitchPlanAsync(request.UserName!, request.SubscriptionId, request.PlanHandle, request.Cancellation)));
}
