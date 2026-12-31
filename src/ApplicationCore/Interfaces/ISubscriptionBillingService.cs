using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. Every member can throw <see cref="BillingUnavailableException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrols the shopper in a plan. Idempotent: while they hold a subscription to the plan that has not ended,
    /// repeated or concurrent calls return that subscription instead of creating another.
    /// </summary>
    /// <exception cref="SubscriptionPlanNotFoundException">The plan is not in the catalog.</exception>
    /// <exception cref="SubscriptionRejectedException">The plan cannot be subscribed to as requested.</exception>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the shopper's subscriptions in every state, newest first.</summary>
    Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
