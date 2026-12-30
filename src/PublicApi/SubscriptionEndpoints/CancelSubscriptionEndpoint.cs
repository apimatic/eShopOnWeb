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
/// Cancels one of the calling shopper's subscriptions immediately. Idempotent: cancelling an already
/// canceled subscription returns it unchanged.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, BillingCustomerIdentity, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ShopperIdentityResolver identities,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await identities.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();
                return await HandleAsync(new CancelSubscriptionRequest(subscriptionId), shopper, billing, cancellationToken);
            })
            .Produces<CancelSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, BillingCustomerIdentity shopper, ISubscriptionBillingService billing)
        => HandleAsync(request, shopper, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, BillingCustomerIdentity shopper,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new CancelSubscriptionResponse(request.CorrelationId());

        var outcome = await billing.CancelAsync(shopper, request.SubscriptionId, cancellationToken);
        response.Subscription = outcome.Subscription.ToDto();
        response.Changed = outcome.Changed;

        return Results.Ok(response);
    }
}
