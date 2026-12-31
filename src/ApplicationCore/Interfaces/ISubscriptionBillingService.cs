using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring subscription billing. Failures surface as <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans this shop currently offers.</summary>
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan, creating their billing customer when needed. Idempotent: a user who
    /// already holds the plan gets the existing subscription back.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>All subscriptions of the user, ended ones included, newest first.</summary>
    Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(BillingUser user, CancellationToken cancellationToken = default);
}
