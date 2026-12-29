using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the caller's subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IMaxioSubscriptionGateway gateway, CancellationToken ct) =>
            {
                var subs = await gateway.ListSubscriptionsAsync(SubscriptionEndpointSupport.UserName(user), ct);
                return Results.Ok(new ListMySubscriptionsResponse(System.Guid.NewGuid()) { Subscriptions = subs });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }
}
