using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to a plan. Repeating the call returns the existing subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken);
}
