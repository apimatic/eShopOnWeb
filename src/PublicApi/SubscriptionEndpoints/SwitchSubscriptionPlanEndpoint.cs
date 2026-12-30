using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan (immediate product change; the new price applies from
/// the next billing period). Idempotent: a subscription already on the plan is returned as-is.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, BillingCaller, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, BillingCallerResolver callers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                request.SubscriptionId = subscriptionId;
                var caller = await callers.ResolveAsync(user, cancellationToken);
                return await HandleAsync(caller, request, billing);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(BillingCaller caller, SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var subscription = await billing.SwitchPlanAsync(caller.Customer, request.SubscriptionId, request.PlanHandle ?? string.Empty, caller.RequestAborted);
        return Results.Ok(new SwitchSubscriptionPlanResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(subscription),
        });
    }
}
