using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The external system of record for recurring billing.
/// </summary>
public interface IBillingProvider
{
    Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the customer, or returns null when it was not accepted because the reference is already in use.
    /// </summary>
    Task<BillingCustomer?> TryCreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);

    Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrolls the customer, or returns null when it was not accepted because the reference is already in use.
    /// </summary>
    Task<BillingSubscription?> TryCreateSubscriptionAsync(BillingCustomer customer, BillingPlan plan, string subscriptionReference, CancellationToken cancellationToken = default);
}
