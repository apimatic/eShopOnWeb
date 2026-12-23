using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations throw
/// <see cref="Exceptions.BillingException"/> when a call does not succeed.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Plans in the configured catalog that are open for sale.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Rejected when a customer with the same reference already exists.</summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>Rejected when the subscription reference has been used before.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default);
}
