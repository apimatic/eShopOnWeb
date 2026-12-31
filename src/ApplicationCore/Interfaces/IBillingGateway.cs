using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations needed from the billing system of record. Both references are unique in that system: creating a
/// second record with the same reference is refused.
/// </summary>
/// <exception cref="BillingRejectedException">The billing system refused the request.</exception>
/// <exception cref="BillingUnavailableException">The outcome of the request is not known.</exception>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The customer's id in the billing system, or null if there is no such customer.</returns>
    Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default);
}
