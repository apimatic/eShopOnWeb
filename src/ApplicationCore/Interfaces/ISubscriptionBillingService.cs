using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, parallel to the one-time Basket → Order flow. The billing system is the
/// system of record: every answer is read from it, nothing is cached locally except the plan catalog.
/// All operations throw <see cref="BillingException"/> on failure.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans a shopper can subscribe to.</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to <paramref name="planHandle"/>, creating their billing customer first when
    /// needed. Idempotent: while the shopper holds a live subscription to that plan, repeating the call
    /// returns that subscription instead of creating another.
    /// </summary>
    Task<CustomerSubscription> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default);

    /// <summary>The shopper's subscriptions; empty when they have never subscribed.</summary>
    Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default);

    /// <summary>Moves one of the shopper's subscriptions to <paramref name="newPlanHandle"/>, immediately. Idempotent.</summary>
    Task<CustomerSubscription> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string newPlanHandle,
        CancellationToken cancellationToken = default);

    /// <summary>Cancels one of the shopper's subscriptions, immediately. Idempotent.</summary>
    Task<CustomerSubscription> CancelAsync(Subscriber subscriber, int subscriptionId,
        CancellationToken cancellationToken = default);
}
