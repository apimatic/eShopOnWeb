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

/// <summary>
/// Subscribes the calling shopper to a plan (idempotent)
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, CallerContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(request, new CallerContext(user.Identity?.Name, service, ct)))
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, CallerContext ctx) =>
        SubscriptionEndpointHelpers.Run(async () =>
        {
            var sub = await ctx.Service.SubscribeAsync(ctx.UserName, request.PlanHandle, ctx.Ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
