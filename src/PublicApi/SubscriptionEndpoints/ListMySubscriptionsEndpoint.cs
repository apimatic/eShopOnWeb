using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the signed-in shopper's subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var response = new ListMySubscriptionsResponse(Guid.NewGuid());
                var identity = SubscriptionEndpointHelper.Identity(user);
                if (identity is null) return Results.Unauthorized();
                try
                {
                    response.Subscriptions.AddRange(await service.ListMySubscriptionsAsync(identity, ct));
                    return Results.Ok(response);
                }
                catch (SubscriptionException ex) { return SubscriptionEndpointHelper.Error(ex, response.CorrelationId()); }
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
