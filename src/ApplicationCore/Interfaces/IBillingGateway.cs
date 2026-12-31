using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing provider, one method per remote call. Every failure is a
/// <see cref="Exceptions.BillingException"/>; the two creates may instead throw
/// <see cref="Exceptions.BillingOutcomeUnknownException"/>, and are never re-sent by the gateway.
/// </summary>
public interface IBillingGateway
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>Null only when the provider says there is no such customer.</returns>
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(BillingCustomerDetails customer);

    /// <summary>All of the customer's subscriptions, ended ones included.</summary>
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    Task<CustomerSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken);
}
