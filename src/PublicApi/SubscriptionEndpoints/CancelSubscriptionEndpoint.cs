using System.Security.Claims;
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
/// Cancels one of the calling shopper's subscriptions immediately.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingCallerResolver callers, ISubscriptionBillingService billing) =>
            {
                var caller = await callers.ResolveAsync(user);
                return await HandleAsync(new CancelSubscriptionRequest(subscriptionId, caller), billing);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var outcome = await billing.CancelAsync(request.Caller, request.SubscriptionId);
        response.Subscription = outcome.Subscription;
        response.Changed = outcome.Changed;

        return Results.Ok(response);
    }
}

public class CancelSubscriptionRequest : BaseRequest
{
    public CancelSubscriptionRequest(int subscriptionId, BillingCustomer caller)
    {
        SubscriptionId = subscriptionId;
        Caller = caller;
    }

    public int SubscriptionId { get; }
    public BillingCustomer Caller { get; }
}
