using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations throw
/// <see cref="Exceptions.BillingRejectedException"/> when a request is refused and
/// <see cref="Exceptions.BillingUnavailableException"/> when the outcome is a failure or unknown.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    /// <remarks>References are unique: creating a second customer with the same one is rejected.</remarks>
    Task<BillingCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<BillingSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <remarks>References are unique, and stay taken after the subscription ends.</remarks>
    Task<BillingSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle,
        CancellationToken cancellationToken = default);
}
