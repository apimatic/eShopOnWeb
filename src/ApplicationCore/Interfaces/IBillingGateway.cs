using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations needed from the billing system of record. Implementations throw
/// <see cref="Exceptions.BillingRejectedException"/> when a request is refused and
/// <see cref="Exceptions.BillingUnavailableException"/> when the outcome is a failure or unknown.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The billing customer id, or null when there is no such customer.</returns>
    Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    Task<long> CreateCustomerAsync(string reference, Shopper shopper, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    Task<CustomerSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle,
        CancellationToken cancellationToken = default);
}
