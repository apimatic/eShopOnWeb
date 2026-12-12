using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: nothing about a
/// shopper's subscriptions is stored locally, so every answer reflects the provider's own records.
/// Failures surface as <see cref="Exceptions.SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans this storefront offers (the configured product family).</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Idempotent per (shopper, plan): a repeat, a race or a retried
    /// call after a dropped connection returns the subscription that already exists instead of
    /// creating a second one.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>The shopper's subscriptions. Never creates anything at the provider.</summary>
    Task<CustomerSubscriptionList> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);
}
