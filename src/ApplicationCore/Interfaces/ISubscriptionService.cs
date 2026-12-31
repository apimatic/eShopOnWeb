using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(string subscriberReference,
        CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to a plan. Safe to repeat: a shopper who already holds the plan gets the
    /// existing subscription back.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken);
}
