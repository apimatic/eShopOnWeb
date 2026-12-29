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

/// <summary>
/// Moves one of the calling user's subscriptions to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint<IResult, SubscriptionRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new SubscriptionRequest { UserName = user.Identity?.Name, SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle, Cancellation = ct }, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, SubscriptionService service) =>
        SubscriptionResults.Run(request, async () => Results.Ok(await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle, request.Cancellation)));
}
