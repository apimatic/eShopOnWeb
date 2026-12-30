using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, with Maxio Advanced Billing as the system of record. Every member throws only
/// <see cref="SubscriptionBillingException"/> (or <see cref="System.OperationCanceledException"/> when the caller's own
/// token is cancelled on a read).
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans (non-archived products) of the configured product family.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>The shopper's subscriptions; empty when they have never subscribed.</summary>
    Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a Maxio customer exists for the shopper and subscribes them to <paramref name="planHandle"/>.
    /// Repeatable: when the shopper already holds a live subscription to that plan it is returned and nothing is created.
    /// Writes are not tied to the caller's connection, so a hang-up never abandons a write half-way.
    /// </summary>
    Task<SubscribeOutcome> SubscribeAsync(BillingCustomer customer, string planHandle);

    /// <summary>Moves one of the shopper's subscriptions to <paramref name="newPlanHandle"/>. Repeatable.</summary>
    Task<ChangeOutcome> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle);

    /// <summary>Cancels one of the shopper's subscriptions immediately. Repeatable.</summary>
    Task<ChangeOutcome> CancelAsync(BillingCustomer customer, int subscriptionId);
}
