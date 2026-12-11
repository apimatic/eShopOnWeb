using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken ct = default);
    Task<SubscribeResult> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken ct = default);
    Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(SubscriberIdentity subscriber, CancellationToken ct = default);
}
