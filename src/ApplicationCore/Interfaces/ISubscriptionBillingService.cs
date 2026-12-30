using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: nothing about
/// subscriptions is stored locally. Failures surface as <see cref="SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans currently offered.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to <paramref name="planHandle"/>, creating their billing customer first if needed.
    /// Idempotent: when the shopper already holds an active subscription to that plan, it is returned and nothing new is created.
    /// </summary>
    Task<SubscriptionChangeResult> SubscribeAsync(BillingCustomerIdentity customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>The shopper's subscriptions, in any state. Empty when they never subscribed.</summary>
    Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(BillingCustomerIdentity customer, CancellationToken cancellationToken = default);

    /// <summary>Moves one of the shopper's subscriptions to <paramref name="newPlanHandle"/>. Idempotent.</summary>
    Task<SubscriptionChangeResult> SwitchPlanAsync(BillingCustomerIdentity customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default);

    /// <summary>Cancels one of the shopper's subscriptions immediately. Idempotent.</summary>
    Task<SubscriptionChangeResult> CancelAsync(BillingCustomerIdentity customer, int subscriptionId, CancellationToken cancellationToken = default);
}
