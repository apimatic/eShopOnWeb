using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: nothing here is
/// persisted locally, and every repeat of a request is settled against the provider's own records.
/// Failures surface as <see cref="Exceptions.SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans a shopper can subscribe to.</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes <paramref name="subscriber"/> to the plan with <paramref name="planHandle"/>.
    /// Idempotent per (subscriber, plan): repeating the call, concurrently or later, returns the same
    /// subscription and never creates a second customer or subscription.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels waiting for the result only before any write starts; once the provider may be acting,
    /// the call runs to completion on its own time budget so a retry finds the record.
    /// </param>
    Task<SubscriptionDetails> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>The subscriptions held by the shopper with <paramref name="userName"/>; empty when they never subscribed.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
