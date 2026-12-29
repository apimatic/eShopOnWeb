using System.Linq;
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
/// Lists the caller's subscriptions (including ended ones, with their state)
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, SubscriptionCaller, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionCaller caller, CancellationToken ct) =>
            {
                return await HandleAsync(user, caller, ct);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, SubscriptionCaller caller, CancellationToken ct)
    {
        var response = new ListMySubscriptionsResponse(System.Guid.NewGuid());
        return await caller.RunAsync("my-subscriptions", response.CorrelationId(), user, async u =>
        {
            var subs = await caller.Subscriptions.ListSubscriptionsAsync(u, ct);
            response.Subscriptions = subs.Select(SubscriptionDto.From).ToList();
            return Results.Ok(response);
        });
    }
}
