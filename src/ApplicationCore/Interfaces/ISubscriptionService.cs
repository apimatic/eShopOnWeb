using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Recurring-subscription billing. The billing system is the system of record.</summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Idempotent: repeats for the same subscriber and plan return the one existing subscription.</summary>
    Task<SubscriptionInfo> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken cancellationToken);

    /// <summary>Never creates anything. A subscriber unknown to billing has no subscriptions.</summary>
    Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(SubscriberIdentity subscriber, CancellationToken cancellationToken);
}
