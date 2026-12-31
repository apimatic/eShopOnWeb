using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to a plan. Repeating the call returns the subscription that already exists.
    /// </summary>
    Task<SubscribeOutcome> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken);
}

/// <summary>The signed-in eShop user, as the billing provider knows them.</summary>
/// <param name="Reference">Stable key linking the eShop user to the Maxio customer.</param>
public record Shopper(string Reference, string Email, string FirstName, string LastName);

public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsTruncated);

public record SubscribeOutcome(SubscriptionDto Subscription, bool AlreadySubscribed);
