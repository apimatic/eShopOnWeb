using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every failure surfaces as a
/// <see cref="Exceptions.BillingException"/>; the Find methods return null only when the provider
/// states that no such record exists.
/// </summary>
public interface IBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);
    /// <summary>Sends at most one request.</summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);
    /// <summary>Sends at most one request.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken cancellationToken);
}
