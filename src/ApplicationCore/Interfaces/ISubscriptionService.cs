using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<BillingPlanList> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Safe to repeat: a shopper who already holds the plan gets that
    /// subscription back.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingShopper shopper, string? planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
