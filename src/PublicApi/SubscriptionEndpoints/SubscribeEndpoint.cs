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

/// <summary>Subscribes the signed-in shopper to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var response = new SubscriptionResponse(Guid.NewGuid());
                var identity = SubscriptionEndpointHelper.Identity(user);
                if (identity is null) return Results.Unauthorized();
                try
                {
                    response.Subscription = await service.SubscribeAsync(identity, request?.PlanHandle, ct);
                    return Results.Ok(response);
                }
                catch (SubscriptionException ex) { return SubscriptionEndpointHelper.Error(ex, response.CorrelationId()); }
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
