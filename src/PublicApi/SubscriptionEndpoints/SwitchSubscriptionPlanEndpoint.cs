using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest? request, ISubscriptionService service, HttpContext http) =>
                await HandleAsync(service, SubscriptionEndpointHelper.UserName(http), subscriptionId, request?.PlanHandle))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }


    public async Task<IResult> HandleAsync(ISubscriptionService service, string userName, int subscriptionId, string? planHandle)
    {
        var sub = await service.SwitchPlanAsync(userName, subscriptionId, planHandle ?? "");
        return Results.Ok(new SubscriptionResponse { Subscription = sub });
    }
}
