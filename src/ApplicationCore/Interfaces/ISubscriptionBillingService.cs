using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync();

    /// <summary>
    /// Subscribes the user to a plan. Idempotent: while the user has a current subscription to the plan,
    /// repeated or concurrent calls return that subscription instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle);

    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(Subscriber subscriber);
}
