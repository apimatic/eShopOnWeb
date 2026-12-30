using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, backed by an external billing system of record.
/// Every member throws <see cref="BillingException"/> on failure.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the plans currently offered.</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan, creating their billing customer on first use. Idempotent: when the
    /// shopper already holds a live subscription to the plan, that subscription is returned and nothing is
    /// created (<see cref="SubscriptionChange.Changed"/> is false).
    /// </summary>
    Task<SubscriptionChange> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the shopper's subscriptions (empty when they have never subscribed).</summary>
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Moves one of the shopper's subscriptions to another plan. Idempotent.</summary>
    Task<SubscriptionChange> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default);

    /// <summary>Cancels one of the shopper's subscriptions immediately. Idempotent.</summary>
    Task<SubscriptionChange> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken = default);
}
