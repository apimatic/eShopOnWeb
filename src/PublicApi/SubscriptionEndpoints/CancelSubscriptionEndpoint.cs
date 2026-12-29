using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ISubscriptionService service, IShopperDirectory directory, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, service, directory, user, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, ISubscriptionService service, IShopperDirectory directory,
        ClaimsPrincipal user, CancellationToken ct) =>
        SubscriptionEndpointSupport.RunAsync(user, directory, ct, async shopper =>
        {
            var view = await service.CancelAsync(shopper, subscriptionId, ct);
            return Results.Ok(new SubscriptionResponse { Subscription = SubscriptionDto.From(view) });
        });
}
