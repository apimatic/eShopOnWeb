using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken ct);
    Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(string userId, string email,
        SubscribeRequest request, CancellationToken ct);
}
