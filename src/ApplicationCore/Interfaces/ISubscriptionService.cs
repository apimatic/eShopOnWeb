using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Recurring-subscription billing; the billing system is the system of record.</summary>
public interface ISubscriptionService
{
    Task<PlanListing> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionInfo> SubscribeAsync(SubscriberIdentity user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(SubscriberIdentity user, CancellationToken ct);
    Task<SubscriptionInfo> SwitchPlanAsync(SubscriberIdentity user, int subscriptionId, string newPlanHandle, CancellationToken ct);
    Task<SubscriptionInfo> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken ct);
}
