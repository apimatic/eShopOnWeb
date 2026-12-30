using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<System.Collections.Generic.IReadOnlyList<SubscriptionDto>> ListMineAsync(string callerName, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string callerName, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string callerName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string callerName, int subscriptionId, CancellationToken ct);
}
