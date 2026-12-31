using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the billing system of record. Implementations throw
/// <see cref="Exceptions.BillingRejectedException"/> when a request is refused and
/// <see cref="Exceptions.BillingUnavailableException"/> when its outcome could not be determined.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The billing system's customer id, or null when there is no such customer.</returns>
    Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken);

    Task<long> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);

    /// <param name="subscriptionReference">Our unique key for the subscription; the billing system rejects duplicates.</param>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string subscriptionReference,
        CancellationToken cancellationToken);
}
