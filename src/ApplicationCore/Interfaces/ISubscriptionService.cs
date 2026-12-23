using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    /// <summary>Lists the plans shoppers can subscribe to, cheapest first.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Idempotent: repeating the call while the shopper has a current
    /// subscription to that plan returns the existing subscription instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the shopper's subscriptions, newest first.</summary>
    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string buyerId, CancellationToken cancellationToken = default);
}
