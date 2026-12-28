using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string identity, string? planHandle, CancellationToken ct);
    Task<SubscriptionList> ListMineAsync(string identity, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string identity, int subscriptionId, string newPlanHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string identity, int subscriptionId, CancellationToken ct);
}
