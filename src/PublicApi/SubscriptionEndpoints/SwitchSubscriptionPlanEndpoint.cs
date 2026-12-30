using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to (see GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Moves one of the authenticated shopper's active subscriptions to another plan, effective immediately.
/// Repeating the request once the subscription is on that plan returns it unchanged.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var reference = SubscriberResolver.ReferenceOf(user);
                if (reference is null)
                {
                    return Results.Unauthorized();
                }
                return await HandleAsync(subscriptionId, request, reference, billing, cancellationToken);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionPlanRequest request, string subscriberReference,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new SubscriptionChangeResponse(request.CorrelationId());
        var outcome = await billing.SwitchPlanAsync(subscriberReference, subscriptionId, request.PlanHandle ?? string.Empty, cancellationToken);
        response.Subscription = SubscriptionDto.From(outcome.Subscription);
        response.AlreadyInRequestedState = outcome.AlreadyInRequestedState;
        return Results.Ok(response);
    }
}
