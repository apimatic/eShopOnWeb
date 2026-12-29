using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionInfo>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionInfo> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionInfo> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
