using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrolls the user in a plan, registering them with the billing system first if needed.
    /// Idempotent: a user who already holds a current subscription to the plan gets that one back.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string email, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the user's subscriptions, ended ones included, newest first.</summary>
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
