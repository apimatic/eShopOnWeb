using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanCatalogResult> GetPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(SubscriptionCaller caller, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(SubscriptionCaller caller, int subscriptionId, string newPlanHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct);
}
