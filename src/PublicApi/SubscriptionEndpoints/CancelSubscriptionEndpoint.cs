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
/// Cancels one of the calling shopper's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelMySubscriptionRequest, CallerContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new CancelMySubscriptionRequest { SubscriptionId = subscriptionId }, new CallerContext(user.Identity?.Name, service, ct)))
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(CancelMySubscriptionRequest request, CallerContext ctx) =>
        SubscriptionEndpointHelpers.Run(async () =>
        {
            var sub = await ctx.Service.CancelAsync(ctx.UserName, request.SubscriptionId, ctx.Ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
