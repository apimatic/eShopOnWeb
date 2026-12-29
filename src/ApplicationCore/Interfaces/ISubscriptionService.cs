using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing system is the system of record; failures surface as
/// <see cref="SubscriptionException"/>.
/// </summary>
public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionSummary> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(SubscriberIdentity subscriber, CancellationToken cancellationToken);
    Task<SubscriptionSummary> SwitchPlanAsync(SubscriberIdentity subscriber, int subscriptionId, string planHandle, CancellationToken cancellationToken);
    Task<SubscriptionSummary> CancelAsync(SubscriberIdentity subscriber, int subscriptionId, CancellationToken cancellationToken);
}
