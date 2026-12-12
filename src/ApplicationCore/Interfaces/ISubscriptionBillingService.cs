using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, backed by an external billing system of record.
/// Every member throws <see cref="BillingException"/> for billing failures.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the plans shoppers can subscribe to.</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to <paramref name="planHandle"/>. A shopper holds at most one live subscription
    /// to the plans of this catalog: a repeated, concurrent or interrupted request for the same plan returns the
    /// one subscription the billing system holds; a request for a different plan while one is live fails with
    /// <see cref="BillingFailureKind.AlreadySubscribedToOtherPlan"/>.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the shopper's subscriptions to the plans of this catalog. Never creates anything.</summary>
    Task<CustomerSubscriptionList> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
