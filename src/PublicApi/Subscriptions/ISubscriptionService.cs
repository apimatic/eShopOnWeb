using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userId, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userId, CancellationToken ct);
}
