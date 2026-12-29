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

/// <summary>Lists the plans (products of the configured product family) shoppers can subscribe to.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                var response = new ListSubscriptionPlansResponse(Guid.NewGuid());
                try
                {
                    var result = await service.ListPlansAsync(ct);
                    response.Plans.AddRange(result.Plans);
                    response.Truncated = result.Truncated;
                    return Results.Ok(response);
                }
                catch (SubscriptionException ex) { return SubscriptionEndpointHelper.Error(ex, response.CorrelationId()); }
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
