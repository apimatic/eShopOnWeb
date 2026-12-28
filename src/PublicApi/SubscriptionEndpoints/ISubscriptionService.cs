using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanCatalog(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
