using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. All members throw <see cref="BillingUnavailableException"/> when
/// the billing provider cannot be reached or cannot serve the request.
/// </summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan. Idempotent: while the user holds a subscription to the plan that
    /// has not ended, repeated or concurrent calls return that subscription instead of creating another.
    /// </summary>
    /// <exception cref="SubscriptionPlanNotFoundException">The plan is not on offer.</exception>
    /// <exception cref="BillingRejectedException">The billing provider refused the signup.</exception>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the user's subscriptions, newest first, including ones that have ended.</summary>
    Task<IReadOnlyList<PlanSubscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default);
}
