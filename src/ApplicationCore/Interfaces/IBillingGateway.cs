using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing provider, which is the system of record for plans, customers and subscriptions.
/// Failures surface as <see cref="Exceptions.BillingException"/>.
/// </summary>
/// <remarks>
/// Writes take no cancellation token: abandoning a write that has been sent only hides its outcome.
/// </remarks>
public interface IBillingGateway
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference);

    Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
}
