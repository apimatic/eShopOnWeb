using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription use cases. The billing system is the system of record: customers and
/// subscriptions are never stored locally, so what a shopper sees is what they will be billed for.
/// </summary>
public interface ISubscriptionService
{
    /// <summary>Lists the plans a shopper can subscribe to.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes a shopper to a plan. Idempotent: repeating the call (double click, client retry,
    /// two browser tabs, two API instances) never produces a second billing customer nor a second
    /// live subscription to the same plan - the existing subscription is returned instead.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription of a shopper, most recent first.</summary>
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string subscriberReference, CancellationToken cancellationToken = default);
}
