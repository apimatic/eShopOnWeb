using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every member throws
/// <see cref="Exceptions.BillingException"/> on failure.
/// </summary>
/// <remarks>
/// The create members take no cancellation token on purpose: once a write is on its way, a caller who
/// gives up must not decide what happens to it.
/// </remarks>
public interface IBillingGateway
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    Task<int> CreateCustomerAsync(NewBillingCustomer customer);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);
}
