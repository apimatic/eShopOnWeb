using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var userName = http.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                try
                {
                    var response = new ListMySubscriptionsResponse();
                    response.Subscriptions.AddRange(await subscriptions.ListSubscriptionsAsync(userName, ct));
                    return Results.Ok(response);
                }
                catch (SubscriptionException ex)
                {
                    return SubscriptionResults.From(ex);
                }
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
