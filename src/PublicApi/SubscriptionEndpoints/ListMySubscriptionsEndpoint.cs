using System;
using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper subscriptions (plan, price, state, next billing date), read from Maxio.
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext http, ISubscriptionService subscriptions) =>
            {
                var userKey = SubscriptionEndpointSupport.GetUserKey(http.User);
                if (userKey is null) return Results.Unauthorized();
                try
                {
                    var list = await subscriptions.ListSubscriptionsAsync(userKey, http.RequestAborted);
                    return Results.Ok(new ListMySubscriptionsResponse(Guid.NewGuid())
                    {
                        Subscriptions = list.Select(SubscriptionEndpointSupport.ToDto).ToList()
                    });
                }
                catch (SubscriptionException ex)
                {
                    return SubscriptionEndpointSupport.ToResult(ex);
                }
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
