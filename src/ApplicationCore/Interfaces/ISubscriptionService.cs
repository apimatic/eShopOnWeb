using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to a plan, or returns the subscription they already have to it. Safe to call
    /// repeatedly and concurrently.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    /// <summary>All of the shopper's subscriptions, newest first, ended ones included.</summary>
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken);

    /// <summary>Settles writes whose outcome was never learned, by asking the provider what it holds.</summary>
    Task SettleClaimsAsync(CancellationToken cancellationToken);
}
