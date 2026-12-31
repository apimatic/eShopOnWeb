using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations report every failure as
/// <see cref="Exceptions.BillingException"/> and never resend a create on their own.
/// Cancellation of <c>cancellationToken</c> during a read surfaces as
/// <see cref="System.OperationCanceledException"/>; during a create it is an unknown outcome.
/// </summary>
public interface IBillingGateway
{
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The billing customer id, or null when there is no customer with this reference.</returns>
    Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    Task<int> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken);
}
