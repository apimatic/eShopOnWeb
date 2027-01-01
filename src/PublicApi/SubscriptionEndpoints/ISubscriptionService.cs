using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, string? idempotencyKey, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, string? idempotencyKey, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, string? idempotencyKey, CancellationToken ct);
}
