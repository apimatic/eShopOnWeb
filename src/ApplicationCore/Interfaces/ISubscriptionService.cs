using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Subscribes the shopper to a plan. Safe to repeat: an existing subscription is returned as is.</summary>
    Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default);
}
