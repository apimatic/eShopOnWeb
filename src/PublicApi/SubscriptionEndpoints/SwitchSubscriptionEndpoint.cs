using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionCommand, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleBody body, ClaimsPrincipal user, ISubscriptionService svc) =>
                await HandleAsync(new SubscriptionCommand(user, subscriptionId, body.Resolve()), svc))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCommand request, ISubscriptionService svc)
        => Results.Ok(await svc.SwitchAsync(request.User, request.SubscriptionId, request.PlanHandle));
}
