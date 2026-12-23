using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the subscription billing system of record. Implementations translate these calls to
/// the provider's API and raise <see cref="Exceptions.BillingException"/> subtypes on failure.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Lists the purchasable plans of the catalog this store is configured for.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds the customer carrying the given eShopOnWeb reference, or null when there is none.</summary>
    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The billing system guarantees a reference is used by at most one
    /// customer and raises <see cref="Exceptions.BillingRejectedException"/> when it is taken.
    /// </summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription (in any state) of a customer.</summary>
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string customerId, CancellationToken cancellationToken = default);

    /// <summary>Reads one subscription, or null when it does not exist.</summary>
    Task<BillingSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes an existing customer to a plan.
    /// </summary>
    /// <param name="customerReference">eShopOnWeb reference of an existing billing customer.</param>
    /// <param name="planHandle">Handle of the plan to subscribe to.</param>
    /// <param name="idempotencyKey">
    /// Token identifying this logical request. A second request carrying the same token shortly
    /// after the first raises <see cref="Exceptions.DuplicateBillingRequestException"/> instead of
    /// creating another subscription.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<BillingSubscription> CreateSubscriptionAsync(string customerReference, string planHandle, string idempotencyKey,
        CancellationToken cancellationToken = default);
}
