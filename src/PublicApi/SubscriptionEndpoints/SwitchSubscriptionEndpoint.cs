using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Move one of the shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchRequest request, ISubscriptionService service, HttpContext http) =>
                SubscriptionEndpointHelper.RunAsync(http, async who =>
                    Results.Ok(await service.SwitchAsync(who, subscriptionId, request.PlanHandle, http.RequestAborted))))
            .Produces<SubscriptionResult>()
            .WithTags("SubscriptionEndpoints");
    }
}
