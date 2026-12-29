using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var name = user.FindFirstValue(ClaimTypes.Name);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                var request = new SwitchSubscriptionPlanRequest { SubscriptionId = subscriptionId, PlanHandle = body?.PlanHandle };
                return await HandleAsync(request, service, name);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionService service, string userName)
    {
        var sub = await service.SwitchPlanAsync(userName, request.SubscriptionId, request.PlanHandle ?? "", default);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}
