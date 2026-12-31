using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync();

    /// <summary>
    /// Enrolls the subscriber in a plan. Idempotent: repeated or concurrent calls for the same subscriber
    /// and plan return the one existing subscription until it ends.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle);

    /// <summary>Lists the user's subscriptions, newest first, including ended ones.</summary>
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userName);
}
