using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every failure surfaces as a <see cref="BillingException"/>.
/// </summary>
public interface IBillingGateway
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The customer's id, or null when the billing system has no customer with this reference.</returns>
    Task<int?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a customer, or returns the existing one when the reference is already taken. Takes no
    /// cancellation token on purpose: abandoning a write half way leaves its outcome unknown.
    /// </summary>
    Task<int> CreateCustomerAsync(NewBillingCustomer customer);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    /// <returns>The subscription, or null when the billing system has none with this reference.</returns>
    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Creates a subscription. Not cancellable, like <see cref="CreateCustomerAsync"/>.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference);
}
