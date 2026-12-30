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
/// Cancels one of the caller's subscriptions immediately. Idempotent: an already-canceled subscription is returned as-is.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, BillingCaller, int, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingCallerResolver callers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await callers.ResolveAsync(user, cancellationToken);
                return await HandleAsync(caller, subscriptionId, billing);
            })
            .Produces<CancelSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(BillingCaller caller, int subscriptionId, ISubscriptionBillingService billing)
    {
        var subscription = await billing.CancelAsync(caller.Customer, subscriptionId, caller.RequestAborted);
        return Results.Ok(new CancelSubscriptionResponse
        {
            Subscription = SubscriptionDto.From(subscription),
        });
    }
}
