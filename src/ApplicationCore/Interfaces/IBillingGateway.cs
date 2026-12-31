using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations throw a
/// <see cref="Exceptions.BillingException"/> when the billing system cannot satisfy a call.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Handle of the catalog (product family) whose plans are sold by this shop.</summary>
    string CatalogHandle { get; }

    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Creates a customer. The reference is unique in the billing system.</summary>
    Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Creates a subscription. The reference is unique in the billing system.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default);
}
