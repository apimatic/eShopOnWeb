using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: implementations
/// keep no local subscription state and settle every repeat against the provider's own records.
/// Failures surface as <see cref="Exceptions.SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans a shopper can subscribe to (the configured product family).</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a billing customer exists for the shopper and enrolls them in the plan. Idempotent per
    /// (shopper, plan): a repeat returns the live subscription the first call created.
    /// </summary>
    Task<CustomerSubscription> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken);

    /// <summary>The shopper's subscriptions, in any state.</summary>
    Task<CustomerSubscriptionList> ListSubscriptionsAsync(BillingShopper shopper, CancellationToken cancellationToken);

    /// <summary>Moves one of the shopper's subscriptions to another plan, effective immediately.</summary>
    Task<CustomerSubscription> SwitchPlanAsync(BillingShopper shopper, int subscriptionId, string planHandle, CancellationToken cancellationToken);

    /// <summary>Cancels one of the shopper's subscriptions, effective immediately.</summary>
    Task<CustomerSubscription> CancelAsync(BillingShopper shopper, int subscriptionId, CancellationToken cancellationToken);
}
