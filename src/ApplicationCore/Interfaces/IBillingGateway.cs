using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Implementations throw
/// <see cref="Exceptions.BillingException"/> when the billing system cannot fulfil a call.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Plans currently offered in the configured catalog.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.DuplicateBillingReferenceException">The reference is already in use.</exception>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.DuplicateBillingReferenceException">The reference is already in use.</exception>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default);
}
