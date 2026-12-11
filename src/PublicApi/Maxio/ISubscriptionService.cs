using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);

    /// <summary>Idempotent: ensures the Maxio customer for the user, then the subscription to the plan.</summary>
    Task<SubscriptionInfo> SubscribeAsync(string userName, string planHandle, CancellationToken ct);

    Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
}
