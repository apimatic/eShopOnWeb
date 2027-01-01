using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, ISubscriptionService service, CancellationToken ct) =>
                await SubscriptionEndpointSupport.Run(user, id => HandleAsync(id, subscriptionId, request, service, ct)))
            .Produces<SubscriptionDto>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(string userId, int subscriptionId, SwitchPlanRequest request, ISubscriptionService service, CancellationToken ct) =>
        Results.Ok(await service.SwitchAsync(userId, subscriptionId, request.PlanHandle, ct));
}
