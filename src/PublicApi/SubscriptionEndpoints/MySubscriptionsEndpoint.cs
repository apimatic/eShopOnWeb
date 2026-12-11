using System.Collections.Generic;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions with live state from Maxio
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService service, HttpContext http, CancellationToken ct) =>
            {
                try
                {
                    return Results.Ok(await service.ListMineAsync(http.User.Identity?.Name, ct));
                }
                catch (SubscriptionException ex)
                {
                    return SubscriptionResults.Failure(ex);
                }
            })
            .Produces<IReadOnlyList<SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }
}
