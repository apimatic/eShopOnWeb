using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>Subscribes the user to a plan. Safe to repeat: a plan already held is returned, not bought twice.</summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken);
}
