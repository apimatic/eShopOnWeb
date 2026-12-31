using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every method throws
/// <see cref="Exceptions.BillingException"/> on failure. The two create methods report
/// <see cref="Exceptions.BillingFailure.OutcomeUnknown"/> whenever the provider may have acted,
/// including when the call was cancelled; any other failure from them means nothing was created.
/// </summary>
public interface IBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>Null only when the provider has no customer with that reference.</returns>
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken);

    /// <returns>Null only when the provider has no subscription with that reference.</returns>
    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);
}
