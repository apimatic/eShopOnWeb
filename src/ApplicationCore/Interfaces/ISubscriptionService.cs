using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    /// <summary>Lists the plans a shopper can subscribe to.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan. Safe to repeat: a user who already holds a subscription to the
    /// plan that has not ended gets that subscription back instead of a second one.
    /// </summary>
    /// <exception cref="SubscriberNotFoundException">No account exists for <paramref name="userName"/>.</exception>
    /// <exception cref="SubscriptionPlanNotFoundException">The plan is not on sale.</exception>
    /// <exception cref="BillingRequestRejectedException">The billing provider refused the signup.</exception>
    /// <exception cref="BillingUnavailableException">The billing provider could not be reached.</exception>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the user's subscriptions, newest first, including ones that have ended.
    /// </summary>
    /// <exception cref="SubscriberNotFoundException">No account exists for <paramref name="userName"/>.</exception>
    /// <exception cref="BillingUnavailableException">The billing provider could not be reached.</exception>
    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
