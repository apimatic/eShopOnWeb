using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated shopper to a plan (idempotent per shopper + plan)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, ISubscriptionService service, HttpContext http) =>
                SubscriptionEndpointHelper.RunAsync(http, async who =>
                {
                    var result = await service.SubscribeAsync(who, request.PlanHandle, http.RequestAborted);
                    return result.AlreadyApplied ? Results.Ok(result) : Results.Created($"api/my-subscriptions", result);
                }))
            .Produces<SubscriptionResult>()
            .WithTags("SubscriptionEndpoints");
    }
}
