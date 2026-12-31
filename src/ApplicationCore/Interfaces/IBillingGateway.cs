using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations report every failure as a
/// <see cref="Exceptions.BillingException"/>, and use
/// <see cref="Exceptions.BillingOutcomeUnknownException"/> only for writes that may have taken effect.
/// </summary>
public interface IBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>Null when no customer has this reference.</returns>
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string reference,
        CancellationToken cancellationToken);

    /// <returns>Null when no subscription has this reference.</returns>
    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);
}
