using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: nothing about a
/// subscription is stored locally, every answer is read from (or confirmed by) the provider.
/// Every member throws <see cref="BillingException"/> for any failure it can classify.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans the shop offers (the configured product family), in provider order.</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures the subscriber exists as a billing customer and holds a live subscription to <paramref name="planHandle"/>.
    /// Idempotent: when the subscriber already holds a live subscription to that plan it is returned and nothing is created.
    /// </summary>
    Task<SubscriptionOutcome> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);

    /// <summary>All subscriptions (any state) held by the subscriber; empty when they were never a billing customer.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string subscriberReference, CancellationToken cancellationToken);

    /// <summary>Moves one of the subscriber's live subscriptions to another plan, effective immediately.</summary>
    Task<SubscriptionOutcome> SwitchPlanAsync(string subscriberReference, int subscriptionId, string planHandle, CancellationToken cancellationToken);

    /// <summary>Cancels one of the subscriber's subscriptions immediately.</summary>
    Task<SubscriptionOutcome> CancelAsync(string subscriberReference, int subscriptionId, CancellationToken cancellationToken);
}
