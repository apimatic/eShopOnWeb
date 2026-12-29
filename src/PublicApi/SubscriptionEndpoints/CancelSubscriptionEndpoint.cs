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
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, int, HttpContext, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext ctx, MaxioSubscriptionService service) =>
                await HandleAsync(subscriptionId, ctx, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, HttpContext ctx, MaxioSubscriptionService service)
    {
        var dto = await service.CancelAsync(ctx.User.GetBillingUser(), subscriptionId, ctx.RequestAborted);
        return Results.Ok(new SubscriptionResponse { Subscription = dto });
    }
}
