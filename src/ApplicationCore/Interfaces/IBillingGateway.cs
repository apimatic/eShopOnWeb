using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. All methods throw <see cref="BillingException"/> on failure.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    Task<BillingCustomer> CreateCustomerAsync(string reference, SubscriberProfile profile, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <param name="idempotencyKey">Requests repeating a key are rejected with <see cref="BillingDuplicateRequestException"/>.</param>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string idempotencyKey,
        CancellationToken cancellationToken = default);
}
