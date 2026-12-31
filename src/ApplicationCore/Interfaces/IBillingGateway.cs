using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Access to the billing system of record. Implementations report failures as
/// <see cref="Exceptions.BillingException"/> subtypes.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The billing customer id, or null when no customer has this reference.</returns>
    Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    Task<int> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    /// <param name="subscriptionReference">Must be unique; the billing system rejects reuse.</param>
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken);
}
