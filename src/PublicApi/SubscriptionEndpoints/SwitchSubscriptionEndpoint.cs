using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to (one returned by GET api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Moves one of the authenticated shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
            {
                var response = new SubscriptionResponse(request.CorrelationId())
                {
                    Subscription = await service.SwitchAsync(user.Identity?.Name, subscriptionId, request.PlanHandle, ct)
                };
                return Results.Ok(response);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

}
