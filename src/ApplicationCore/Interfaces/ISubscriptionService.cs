using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan. Safe to repeat and to call concurrently: a user never ends up with more than
    /// one billing customer, nor with more than one running subscription to the same plan.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle);

    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
