using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>Recurring-subscription billing; the billing system of record is external.</summary>
public interface ISubscriptionService
{
    Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken);

    /// <param name="idempotencyKey">Caller's key; the same key is the same request. Null/blank = new work.</param>
    Task<SubscriptionInfo> SubscribeAsync(Subscriber subscriber, string planHandle, string? idempotencyKey, CancellationToken cancellationToken);

    Task<SubscriptionInfo> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, string? idempotencyKey, CancellationToken cancellationToken);

    Task<SubscriptionInfo> CancelAsync(Subscriber subscriber, int subscriptionId, string? idempotencyKey, CancellationToken cancellationToken);
}
