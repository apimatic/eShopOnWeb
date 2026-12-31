using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the billing system of record. References are assigned by us and unique per kind of resource; creating a
/// resource whose reference exists, or not learning the outcome of a create, raises
/// <see cref="Exceptions.BillingWriteUnconfirmedException"/>.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Lists the plans on offer. Suitable for browsing: the result can be slightly stale.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds a plan on offer by handle, always asking the provider.</summary>
    Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default);
}
