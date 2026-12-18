using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscribeResult> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(SubscriptionUser user, CancellationToken cancellationToken = default);
}
