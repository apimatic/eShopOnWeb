using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscription billing, with Maxio Advanced Billing as the system of record.</summary>
public interface ISubscriptionService
{
    Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
