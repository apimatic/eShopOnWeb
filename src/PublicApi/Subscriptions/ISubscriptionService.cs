using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListForUserAsync(SubscriptionUser user, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(SubscriptionUser user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(SubscriptionUser user, int subscriptionId, CancellationToken ct);
}
