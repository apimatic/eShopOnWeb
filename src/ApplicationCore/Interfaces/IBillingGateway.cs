using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations this application needs from the billing system of record. Every method throws
/// <see cref="BillingProviderException"/> when the billing system fails or cannot be reached, and the create
/// methods throw <see cref="BillingRequestRejectedException"/> when it refuses the request.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The plan, or null when it does not exist, is archived, or is outside the configured catalog.</returns>
    Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default);

    Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default);

    Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <param name="subscriptionReference">
    /// Unique across the billing system, which rejects a second subscription carrying the same reference.
    /// </param>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default);
}
