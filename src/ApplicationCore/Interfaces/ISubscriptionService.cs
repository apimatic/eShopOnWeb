using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan. Idempotent: repeated or concurrent calls return the user's
    /// existing subscription to that plan rather than creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists all of the user's subscriptions, current ones first.</summary>
    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
