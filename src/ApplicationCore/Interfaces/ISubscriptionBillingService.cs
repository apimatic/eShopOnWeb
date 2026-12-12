using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. Runs beside (not instead of) the one-time Basket/Order flow;
/// the billing system of record owns plans, customers and subscriptions.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="customer"/> and subscribes it to
    /// <paramref name="productHandle"/>. Safe to call twice: a repeated or concurrent call never
    /// creates a second customer or a second subscription to the same plan.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string productHandle, CancellationToken cancellationToken = default);

    Task<CustomerSubscriptions> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);
}
