using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct);

    /// <returns>The subscription and whether it was newly created (false = the caller already held it).</returns>
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle, CancellationToken ct);

    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);

    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);

    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
