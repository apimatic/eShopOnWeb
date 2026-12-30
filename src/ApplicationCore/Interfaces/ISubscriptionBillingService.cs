using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: plans, the
/// shopper's billing customer and their subscriptions all live there, nothing is stored locally.
/// Failures surface as <see cref="Exceptions.SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans offered for subscription (the configured product family).</summary>
    Task<BillingList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>The shopper's subscriptions, in any state. Empty when they have never subscribed.</summary>
    Task<BillingList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to <paramref name="planHandle"/>, creating their billing customer first if needed.
    /// Idempotent: when they already hold a live subscription to that plan, it is returned and nothing is created.
    /// </summary>
    Task<SubscriptionOutcome> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken);

    /// <summary>Moves one of the shopper's subscriptions to <paramref name="planHandle"/>, immediately.</summary>
    Task<SubscriptionOutcome> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken cancellationToken);

    /// <summary>Cancels one of the shopper's subscriptions, immediately.</summary>
    Task<SubscriptionOutcome> CancelAsync(string userName, int subscriptionId, CancellationToken cancellationToken);
}
