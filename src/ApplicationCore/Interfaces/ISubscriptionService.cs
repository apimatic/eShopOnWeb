using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity user, string planHandle, CancellationToken ct);
    Task<SubscriptionListResult> ListSubscriptionsAsync(SubscriberIdentity user, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(SubscriberIdentity user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken ct);
}
