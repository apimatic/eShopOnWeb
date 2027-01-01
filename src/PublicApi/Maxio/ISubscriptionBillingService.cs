using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionBillingService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userReference, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userReference, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userReference, int subscriptionId, CancellationToken ct);
}
