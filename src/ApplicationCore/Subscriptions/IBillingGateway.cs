using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The billing system of record. Customers and subscriptions are addressed by references that
/// eShopOnWeb chooses, so no local mapping table is needed.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    /// <exception cref="BillingRejectedException">Including when the reference is already taken.</exception>
    Task<long> CreateCustomerAsync(string reference, Subscriber subscriber, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<BillingSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    /// <exception cref="BillingRejectedException">Including when the reference is already taken.</exception>
    Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken);
}
