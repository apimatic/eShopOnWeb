using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan. Idempotent per user and plan: while the user has a current
    /// subscription to the plan, that subscription is returned instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the user's subscriptions, including ended ones, newest first.</summary>
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
