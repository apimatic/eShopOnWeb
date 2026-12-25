using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken);
    Task<(ShopperSubscription Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken);
}
