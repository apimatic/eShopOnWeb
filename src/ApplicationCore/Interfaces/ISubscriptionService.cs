using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    /// <summary>Plans a shopper can subscribe to.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrols the buyer in the plan. Idempotent: repeating the call (double-click, retry, a second
    /// app instance) returns the buyer's existing subscription instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(SubscriptionBuyer buyer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>The buyer's subscriptions, newest first, read live from the billing system.</summary>
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string buyerId, CancellationToken cancellationToken = default);
}
