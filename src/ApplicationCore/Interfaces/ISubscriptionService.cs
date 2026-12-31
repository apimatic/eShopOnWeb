using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to a plan. Safe to repeat: a shopper has at most one running
    /// subscription per plan, however many times or how concurrently this is called.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken);

    /// <summary>Settles writes whose outcome was not known when their request ended.</summary>
    Task SettleOutstandingAsync(CancellationToken cancellationToken);
}
