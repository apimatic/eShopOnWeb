using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the caller to a plan (idempotent per user + plan).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ISubscriptionService service, HttpContext http) =>
                await HandleAsync(service, SubscriptionEndpointHelper.UserName(http), request?.PlanHandle))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }


    public async Task<IResult> HandleAsync(ISubscriptionService service, string userName, string? planHandle)
    {
        var sub = await service.SubscribeAsync(userName, planHandle);
        return Results.Ok(new SubscriptionResponse { Subscription = sub });
    }
}
