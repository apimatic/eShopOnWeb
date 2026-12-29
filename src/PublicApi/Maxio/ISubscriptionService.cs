using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Subscription capability backed by Maxio Advanced Billing. Throws <see cref="SubscriptionException"/> only.</summary>
public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionActionResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<SubscriptionListResult> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionActionResult> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionActionResult> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
