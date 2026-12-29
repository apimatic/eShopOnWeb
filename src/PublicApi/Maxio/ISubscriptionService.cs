using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(MaxioUser user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(MaxioUser user, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(MaxioUser user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(MaxioUser user, int subscriptionId, CancellationToken ct);
}
