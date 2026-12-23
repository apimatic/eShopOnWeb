using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Access to the external billing system of record. Implementations throw
/// <see cref="Exceptions.BillingRequestRejectedException"/> when a request is refused and
/// <see cref="Exceptions.BillingUnavailableException"/> for every other failure.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
    Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);
    Task<Subscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default);
}
