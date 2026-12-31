using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. References are chosen by this app and must be unique in the billing
/// system: creating a second record with a reference already in use is rejected.
/// Implementations report failures as <see cref="Exceptions.BillingException"/> or a subclass.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken);
}
