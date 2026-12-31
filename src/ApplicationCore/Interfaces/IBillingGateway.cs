using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. All failures surface as <see cref="BillingException"/>.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Plans currently offered in the configured catalog.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>The billing customer ID for a reference, or null if there is none.</summary>
    Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. References are unique in the billing system, so this throws
    /// <see cref="BillingError.Rejected"/> if a customer with the same reference already exists.
    /// </summary>
    Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes a customer to a plan, billed by invoice. The reference is unique in the billing
    /// system, so this throws <see cref="BillingError.Rejected"/> if it has already been used.
    /// </summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default);
}
