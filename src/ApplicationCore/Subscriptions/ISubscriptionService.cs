using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the user to a plan. Safe to repeat: a user who already has a subscription to the
    /// plan that hasn't ended gets that subscription back.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

/// <summary>
/// Looks up the shopper behind an authenticated user name.
/// </summary>
public interface ISubscriberDirectory
{
    Task<Subscriber?> FindAsync(string userName);
}
