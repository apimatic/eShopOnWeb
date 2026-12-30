using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing system is the system of record: every answer is read from it,
/// and every write is idempotent per (shopper, intent) — repeating a request returns the same outcome.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Plans shoppers can subscribe to.</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>The shopper's subscriptions (empty when the shopper has never subscribed).</summary>
    Task<CustomerSubscriptionList> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Ensures the billing customer exists and subscribes it to <paramref name="planHandle"/>.</summary>
    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Moves one of the shopper's subscriptions to <paramref name="newPlanHandle"/>.</summary>
    Task<CustomerSubscription> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default);

    /// <summary>Cancels one of the shopper's subscriptions immediately.</summary>
    Task<CustomerSubscription> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken = default);
}
