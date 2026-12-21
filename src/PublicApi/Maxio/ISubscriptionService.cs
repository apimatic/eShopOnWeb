using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string? userName, CancellationToken ct);
}
