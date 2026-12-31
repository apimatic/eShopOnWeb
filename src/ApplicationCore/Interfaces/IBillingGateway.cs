using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations must reject a customer or subscription whose
/// reference is already in use, and signal failures with
/// <see cref="Exceptions.BillingException"/> subclasses.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The customer's id, or null when there is no such customer.</returns>
    Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken);

    /// <returns>The new customer's id.</returns>
    Task<long> CreateCustomerAsync(string customerReference, Shopper shopper, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);

    Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken);
}
