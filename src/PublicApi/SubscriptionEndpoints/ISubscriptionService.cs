using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(Caller caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(Caller caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(Caller caller, int subscriptionId, CancellationToken ct);
}
