using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);

    /// <returns>The subscription, and whether this call created it (false = the user already held it).</returns>
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle, CancellationToken ct);

    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct);

    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);

    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
