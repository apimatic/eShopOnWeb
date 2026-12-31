using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the billing system of record for recurring subscriptions.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The plan, or null when the configured catalog has no active plan with that handle.</returns>
    Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId,
        string planHandle,
        string subscriptionReference,
        CancellationToken cancellationToken);
}
