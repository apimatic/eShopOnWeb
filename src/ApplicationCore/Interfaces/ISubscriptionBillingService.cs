using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing system is the system of record: nothing here is stored locally.
/// Every failure surfaces as <see cref="Exceptions.SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the plans of the configured product family.</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="customer"/> and subscribes it to <paramref name="planHandle"/>.
    /// Idempotent: when the customer already holds a live subscription to that plan, that subscription is returned and
    /// nothing new is created.
    /// </summary>
    Task<SubscriptionWriteResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription the shopper holds (any state). Never creates a billing customer.</summary>
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Moves one of the shopper's subscriptions to <paramref name="newPlanHandle"/>, effective immediately.</summary>
    Task<SubscriptionWriteResult> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default);

    /// <summary>Cancels one of the shopper's subscriptions, effective immediately.</summary>
    Task<SubscriptionWriteResult> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken = default);
}
