using System;
using System.Linq;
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
/// Lists the signed-in shopper's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct) =>
            {
                var response = new ListSubscriptionsResponse(Guid.NewGuid());
                var username = SubscriptionEndpointSupport.Username(user);
                if (username is null) return SubscriptionEndpointSupport.Unauthorized();
                try
                {
                    var items = await subscriptions.MySubscriptions(username, ct);
                    response.Subscriptions = items.Select(SubscriptionDto.From).ToList();
                    return Results.Ok(response);
                }
                catch (MaxioException ex)
                {
                    return SubscriptionEndpointSupport.Failure(ex, response.CorrelationId());
                }
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
