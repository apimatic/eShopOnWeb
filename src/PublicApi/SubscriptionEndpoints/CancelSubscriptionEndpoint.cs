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

/// <summary>
/// Cancels one of the authenticated shopper's subscriptions immediately.
/// Repeating the request once the subscription is canceled returns it unchanged.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var reference = SubscriberResolver.ReferenceOf(user);
                if (reference is null)
                {
                    return Results.Unauthorized();
                }
                return await HandleAsync(subscriptionId, reference, billing, cancellationToken);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, string subscriberReference,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new SubscriptionChangeResponse();
        var outcome = await billing.CancelAsync(subscriberReference, subscriptionId, cancellationToken);
        response.Subscription = SubscriptionDto.From(outcome.Subscription);
        response.AlreadyInRequestedState = outcome.AlreadyInRequestedState;
        return Results.Ok(response);
    }
}
