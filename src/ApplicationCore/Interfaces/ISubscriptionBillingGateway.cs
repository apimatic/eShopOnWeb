using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the recurring-billing system of record.
/// All operations throw <see cref="BillingUnavailableException"/> when it can't be reached or doesn't answer as expected.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The billing customer's id, or null when there is no customer with that reference.</returns>
    Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="BillingRejectedException">Refused, e.g. because the reference is already taken.</exception>
    Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="BillingRejectedException">Refused, e.g. because the reference is already taken.</exception>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default);
}
