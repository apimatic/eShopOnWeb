using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Recurring subscriptions, held by an external billing system of record.</summary>
public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan. Repeating the call, even concurrently, never creates a second customer
    /// or a second live subscription to the same plan.
    /// </summary>
    /// <exception cref="Exceptions.SubscriptionPlanNotFoundException">The plan is not one <see cref="ListPlansAsync"/> offers.</exception>
    /// <exception cref="Exceptions.BillingProviderException">The billing system refused the request or could not be used.</exception>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
