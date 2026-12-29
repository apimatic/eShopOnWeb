using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Recurring-subscription billing; the billing system of record is external.</summary>
public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionInfo> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(SubscriptionUser user, CancellationToken cancellationToken);
    Task<SubscriptionInfo> SwitchPlanAsync(SubscriptionUser user, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken);
    Task<SubscriptionInfo> CancelAsync(SubscriptionUser user, int subscriptionId, CancellationToken cancellationToken);
}
