using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations throw
/// <see cref="Exceptions.BillingException"/> subclasses on failure.
/// </summary>
public interface IBillingGateway
{
    /// <summary>The non-archived plans of the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.DuplicateBillingReferenceException">The reference is already taken.</exception>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.DuplicateBillingReferenceException">The reference is already taken.</exception>
    Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default);
}
