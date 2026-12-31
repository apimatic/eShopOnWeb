using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record for subscriptions.
/// </summary>
/// <remarks>
/// Every member throws <see cref="BillingUnavailableException"/> when the billing system cannot be used.
/// The create members throw <see cref="BillingRequestRejectedException"/> when it declines the request,
/// which includes a reference that is already in use: references are unique, even for ended subscriptions.
/// </remarks>
public interface ISubscriptionBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default);
}
