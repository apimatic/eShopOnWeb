using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the external subscription billing system of record.
/// References are identifiers assigned by eShopOnWeb which the billing system guarantees to be unique.
/// </summary>
/// <remarks>
/// Implementations throw <see cref="Exceptions.BillingRequestRejectedException"/> when a request is refused,
/// <see cref="Exceptions.BillingUnavailableException"/> when the outcome of a request is unknown or it could not be
/// served, and <see cref="Exceptions.BillingConfigurationException"/> when the integration is set up incorrectly.
/// </remarks>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The billing system's customer id, or null when there is no such customer.</returns>
    Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default);

    Task<long> CreateCustomerAsync(string customerReference, Subscriber subscriber, CancellationToken cancellationToken = default);

    /// <returns>All of the customer's subscriptions, in any state, newest first.</returns>
    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<PlanSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default);

    Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken = default);
}
