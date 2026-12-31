using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring subscriptions, with an external billing provider as the system of record.
/// Failures surface as <see cref="Exceptions.SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Subscribes the shopper to a plan. Repeating the call never creates a second subscription.</summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);

    /// <summary>Settles creates whose outcome was left open. Returns how many were settled.</summary>
    Task<int> SettleOpenClaimsAsync(CancellationToken cancellationToken = default);
}
