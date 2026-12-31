using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations the store needs from the billing system of record.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);

    /// <returns>The customer's id, or null when no customer has this reference.</returns>
    Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    /// <returns>The new customer's id, or null when the reference is already in use.</returns>
    Task<long?> TryCreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<Subscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    /// <returns>The new subscription, or null when the reference is already in use.</returns>
    Task<Subscription?> TryCreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken);
}
