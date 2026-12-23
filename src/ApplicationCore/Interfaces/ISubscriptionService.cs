using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription use cases. The billing system is the system of record; nothing
/// about a subscription is stored in eShopOnWeb's own databases.
/// </summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Idempotent: while the shopper holds a subscription to
    /// the plan that has not ended, that subscription is returned and nothing new is created.
    /// </summary>
    /// <param name="planHandle">The plan to subscribe to, or null for the default plan.</param>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string? planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the shopper's subscriptions, newest first. Never creates anything.</summary>
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
