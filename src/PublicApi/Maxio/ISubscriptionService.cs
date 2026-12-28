using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<SubscriptionList> GetMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
