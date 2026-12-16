using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionGetRequest
{
    public SubscriptionGetRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; }
}

/// <summary>
/// Returns one of the signed-in shopper's subscriptions, including whether they owe money on it.
/// </summary>
public class SubscriptionGetEndpoint : IEndpoint<IResult, SubscriptionGetRequest>
{
    private readonly MaxioBillingService _billing;

    public SubscriptionGetEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            async (int subscriptionId, CancellationToken cancellationToken) =>
                await HandleAsync(new SubscriptionGetRequest(subscriptionId), cancellationToken))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
    }

    public Task<IResult> HandleAsync(SubscriptionGetRequest request) =>
        HandleAsync(request, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscriptionGetRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var shopper = await _billing.GetShopperAsync(cancellationToken);
            var customer = await _billing.ResolveCustomerAsync(shopper, cancellationToken);
            if (customer.Id is null
                || !await _billing.IsOwnedAsync(customer.Id.Value, request.SubscriptionId, cancellationToken))
            {
                return MaxioResults.Fail(404, "Subscription not found.");
            }

            var subscription = await _billing.ReadSubscriptionAsync(request.SubscriptionId, cancellationToken);
            if (subscription.BalanceInCents is null)
            {
                return MaxioResults.Fail(502, "Maxio did not return the subscription balance.");
            }

            var dto = MaxioDtos.ToSubscription(subscription);
            dto.Paid = subscription.BalanceInCents.Value <= 0;
            return Results.Ok(dto);
        }
        catch (Exception exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
