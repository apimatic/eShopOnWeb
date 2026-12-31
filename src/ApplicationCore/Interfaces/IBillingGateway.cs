using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations needed from the billing system of record. Failures surface as
/// <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The id of the customer with the given reference, or null when there is none.</returns>
    Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default);

    /// <remarks>
    /// Fails with <see cref="Exceptions.BillingError.ReferenceTaken"/> when a customer with the reference exists,
    /// which must hold for concurrent callers too.
    /// </remarks>
    Task<long> CreateCustomerAsync(string reference, Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <remarks>
    /// Fails with <see cref="Exceptions.BillingError.ReferenceTaken"/> when a subscription with the reference exists,
    /// which must hold for concurrent callers too.
    /// </remarks>
    Task<CustomerSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle, CancellationToken cancellationToken = default);
}
