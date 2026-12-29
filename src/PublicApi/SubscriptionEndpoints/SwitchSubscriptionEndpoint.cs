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

/// <summary>Moves one of the shopper's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var response = new SubscriptionResponse(Guid.NewGuid());
                var identity = SubscriptionEndpointHelper.Identity(user);
                if (identity is null) return Results.Unauthorized();
                try
                {
                    response.Subscription = await service.SwitchPlanAsync(identity, subscriptionId, request?.PlanHandle ?? string.Empty, ct);
                    return Results.Ok(response);
                }
                catch (SubscriptionException ex) { return SubscriptionEndpointHelper.Error(ex, response.CorrelationId()); }
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelper.TAG);
    }
}
