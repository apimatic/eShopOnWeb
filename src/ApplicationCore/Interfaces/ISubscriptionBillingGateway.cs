using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every failure surfaces as a
/// <see cref="Exceptions.BillingException"/>; "not found" is null and never stands for a failure.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the customer, or returns the one already stored under the reference. A dropped connection
    /// is settled by reading the customer back before this returns.
    /// </summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(int customerId, string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the subscription. A dropped connection is settled by reading the subscription back by its
    /// reference before this returns.
    /// </summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken);
}
