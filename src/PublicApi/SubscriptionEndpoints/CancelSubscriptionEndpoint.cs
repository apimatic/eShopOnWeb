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
/// Cancels one of the calling shopper's subscriptions, effective immediately. Idempotent: cancelling an
/// already-ended subscription returns it unchanged.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, Subscriber, CancellationToken>
{
    private readonly ISubscriptionBillingService _billing;

    public CancelSubscriptionEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriberResolver subscribers, CancellationToken cancellationToken) =>
            {
                var subscriber = await subscribers.ResolveAsync(user);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, subscriber, cancellationToken);
            })
            .Produces<SubscriptionChangedResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, Subscriber subscriber, CancellationToken cancellationToken)
    {
        var response = new SubscriptionChangedResponse(request.CorrelationId());

        var subscription = await _billing.CancelAsync(subscriber, request.SubscriptionId, cancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);

        return Results.Ok(response);
    }
}
