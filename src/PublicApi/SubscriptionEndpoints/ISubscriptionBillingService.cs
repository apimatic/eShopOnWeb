using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlansResponse> ListPlansAsync(int page, CancellationToken cancellationToken);

    Task<SubscriptionActionResponse> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken);

    Task ReconcilePendingAsync(CancellationToken cancellationToken);
}
