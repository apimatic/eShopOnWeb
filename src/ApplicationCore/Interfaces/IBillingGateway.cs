using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations throw
/// <see cref="Exceptions.BillingException"/> on failure.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken);
}
