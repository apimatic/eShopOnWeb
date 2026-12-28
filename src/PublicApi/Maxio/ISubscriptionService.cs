using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlansResult> GetPlansAsync(CancellationToken ct);

    /// <param name="planHandle">null means the configured default plan</param>
    Task<SubscribeResult> SubscribeAsync(string userName, string email, string? planHandle, CancellationToken ct);

    Task<SubscriptionsResult> ListAsync(string userName, CancellationToken ct);

    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);

    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
