using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(SubscriptionShopper shopper, string planHandle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(SubscriptionShopper shopper,
        CancellationToken cancellationToken);
}
