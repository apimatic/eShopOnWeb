using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Failures surface as <see cref="Exceptions.BillingException"/>.
/// The two writes take no cancellation token on purpose: abandoning a write because the caller went away
/// would leave its outcome unknown.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<int?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken);
    Task<int> CreateCustomerAsync(Shopper shopper);
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string subscriptionReference);
    Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);
}
