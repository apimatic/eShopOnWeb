using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Primitive operations of the billing system of record.
/// Failures surface as <see cref="Exceptions.BillingException"/>s.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.BillingRejectedException">Also thrown when the reference is already in use.</exception>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.BillingRejectedException">Also thrown when the reference is already in use.</exception>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default);
}
