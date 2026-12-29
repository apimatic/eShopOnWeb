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
/// Lists the calling shopper's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, SubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) => await HandleAsync(user, service, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointHelpers.Run(async () =>
        {
            var (items, complete) = await service.ListMineAsync(user.Identity?.Name, ct);
            var response = new ListMySubscriptionsResponse(System.Guid.NewGuid()) { IsComplete = complete };
            response.Subscriptions.AddRange(items);
            return Results.Ok(response);
        });
}
