using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Any member can throw <see cref="BillingUnavailableException"/>.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="BillingDuplicateException">The customer reference is already in use.</exception>
    /// <exception cref="BillingRequestRejectedException">The customer details were refused.</exception>
    Task<long> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="BillingDuplicateException">The subscription reference is already in use.</exception>
    /// <exception cref="BillingRequestRejectedException">The subscription was refused.</exception>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string reference, CancellationToken cancellationToken = default);
}
