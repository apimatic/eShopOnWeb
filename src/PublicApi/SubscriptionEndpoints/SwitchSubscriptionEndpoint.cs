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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionCall, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleBody? body, ClaimsPrincipal user, CancellationToken ct, ISubscriptionService service) =>
                await HandleAsync(new SubscriptionCall
                {
                    UserName = user.Identity?.Name, SubscriptionId = subscriptionId, PlanHandle = body?.PlanHandle, Ct = ct,
                }, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionCall request, ISubscriptionService service) =>
        SubscriptionResults.Run(() => service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle, request.Ct));
}
