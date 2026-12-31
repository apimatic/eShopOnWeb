using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to a plan. Repeating the call, even concurrently, never creates a second
    /// customer or a second live subscription to the same plan.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken);
}
