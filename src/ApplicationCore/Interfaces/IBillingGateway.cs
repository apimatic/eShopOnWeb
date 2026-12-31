using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations report failures as
/// <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Plans currently on sale in the configured catalog.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <param name="deduplicationToken">
    /// A second request carrying a token the billing system has already seen fails with
    /// <see cref="Exceptions.BillingError.Conflict"/>.
    /// </param>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string deduplicationToken,
        CancellationToken cancellationToken = default);
}
