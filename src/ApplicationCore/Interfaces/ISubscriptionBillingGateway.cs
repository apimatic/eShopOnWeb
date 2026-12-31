using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Port to the billing system of record.</summary>
public interface ISubscriptionBillingGateway
{
    /// <summary>Lists the plans currently offered for sale.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the billing system's customer id for our reference, or null if there is none.</summary>
    Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.BillingReferenceTakenException">The customer already exists.</exception>
    Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <param name="subscriptionReference">
    /// Unique key for this signup. The billing system accepts a given reference only once, which makes
    /// duplicate submissions fail instead of creating a second subscription.
    /// </param>
    /// <exception cref="Exceptions.BillingReferenceTakenException">This signup was already submitted.</exception>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default);
}
