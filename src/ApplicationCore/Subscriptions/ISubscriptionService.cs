using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct);
    Task<UserSubscription> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<UserSubscription>> ListMineAsync(SubscriberIdentity who, CancellationToken ct);
    Task<UserSubscription> SwitchPlanAsync(SubscriberIdentity who, long subscriptionId, string planHandle, CancellationToken ct);
    Task<UserSubscription> CancelAsync(SubscriberIdentity who, long subscriptionId, CancellationToken ct);
}
