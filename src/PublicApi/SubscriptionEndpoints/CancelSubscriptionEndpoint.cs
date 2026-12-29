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
/// Cancels one of the shopper's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, service, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct)
    {
        try
        {
            return Results.Ok(await service.CancelAsync(user, subscriptionId, ct));
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointResults.Failure(ex);
        }
    }
}
