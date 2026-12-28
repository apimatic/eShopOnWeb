using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the authenticated user's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, SwitchPlanRequestBody body, ISubscriptionService service, CancellationToken ct) =>
                SubscriptionHttp.Run(async () =>
                    Results.Ok(await service.SwitchAsync(SubscriptionHttp.UserName(user), subscriptionId, body?.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .Produces<ErrorBody>(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }
}
