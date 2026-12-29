using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeResult(SubscriptionDto Subscription, bool Created);

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId);
}
