using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Idempotent: while the shopper has a subscription to the plan,
    /// repeated or concurrent calls return that subscription instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the shopper's subscriptions, newest first, including those that have ended.
    /// </summary>
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default);
}
