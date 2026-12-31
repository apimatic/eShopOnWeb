using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations needed from the billing system of record.
/// Implementations throw <see cref="Exceptions.BillingRejectedException"/> when a request is refused and
/// <see cref="Exceptions.BillingUnavailableException"/> when its outcome is unknown or it could not be made.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the user's billing customer. As with subscriptions, the reference is unique.
    /// </summary>
    Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription. <paramref name="reference"/> is unique in the billing system,
    /// so a second request with the same value is rejected rather than creating a duplicate.
    /// </summary>
    Task<Subscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default);
}
