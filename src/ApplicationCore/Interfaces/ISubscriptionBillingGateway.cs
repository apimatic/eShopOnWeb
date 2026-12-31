using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The external billing system of record. References are chosen by this application and are unique within the
/// billing system: creating a second record with the same reference is rejected with a
/// <see cref="Exceptions.BillingRejectedException"/>.
/// All members throw <see cref="Exceptions.BillingUnavailableException"/> when no usable answer was obtained.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The customer's billing id, or null when there is no such customer.</returns>
    Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken);

    Task<long> CreateCustomerAsync(string customerReference, string email, CancellationToken cancellationToken);

    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    /// <returns>The subscription, or null when there is no such subscription.</returns>
    Task<Subscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);

    Task<Subscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken);
}
