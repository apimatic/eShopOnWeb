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
/// Moves one of the calling shopper's subscriptions to another plan. Idempotent: switching to the plan
/// the subscription is already on returns it unchanged.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, BillingCustomerIdentity, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user,
             ShopperIdentityResolver identities, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await identities.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, shopper, billing, cancellationToken);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, BillingCustomerIdentity shopper, ISubscriptionBillingService billing)
        => HandleAsync(request, shopper, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, BillingCustomerIdentity shopper,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new SwitchSubscriptionPlanResponse(request.CorrelationId());

        var outcome = await billing.SwitchPlanAsync(shopper, request.SubscriptionId, request.EffectivePlanHandle(), cancellationToken);
        response.Subscription = outcome.Subscription.ToDto();
        response.Changed = outcome.Changed;

        return Results.Ok(response);
    }
}
