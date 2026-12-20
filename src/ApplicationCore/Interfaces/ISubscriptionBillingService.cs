using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Application-facing abstraction over the external recurring-billing system of record.
/// Implementations must map eShopOnWeb identities and plans onto provider entities
/// without leaking provider wire formats into the application.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the subscription plans available to eShopOnWeb shoppers.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a provider customer exists for the shopper and subscribes them to the plan.
    /// Repeated calls for the same shopper and plan are idempotent.
    /// </summary>
    Task<SubscriptionDetails> SubscribeAsync(SubscriptionSubscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the subscriptions belonging to the shopper, if they have any.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsForSubscriberAsync(string userId, CancellationToken cancellationToken = default);
}
