using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription capability exposed to the application. Maxio remains the billing
/// system of record; this service only projects its catalog and subscription state.
/// </summary>
public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Idempotently enrolls the owner in a plan. Repeating the same call returns the
    /// existing subscription instead of creating a second one.
    /// </summary>
    Task<SubscriptionDetails> SubscribeAsync(SubscriptionOwner owner, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(SubscriptionOwner owner, CancellationToken cancellationToken = default);
}
