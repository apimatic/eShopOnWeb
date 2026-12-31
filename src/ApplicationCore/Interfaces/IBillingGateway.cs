using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations eShopOnWeb needs from the external billing system of record. Every method throws a
/// <see cref="Exceptions.BillingException"/> on failure.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The billing system's customer id, or null if there is no customer with that reference.</returns>
    Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken = default);

    /// <summary>Creates the customer. Rejected if <see cref="Subscriber.Reference"/> is already in use.</summary>
    Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default);

    /// <summary>Creates the subscription. Rejected if <paramref name="subscriptionReference"/> is already in use.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default);
}
