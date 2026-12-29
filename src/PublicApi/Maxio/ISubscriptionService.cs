using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle, CancellationToken ct);
    Task<SubscriptionListResult> ListMySubscriptionsAsync(string reference, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string reference, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string reference, int subscriptionId, CancellationToken ct);
}
