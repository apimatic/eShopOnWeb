using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the buyer to a plan. Safe to repeat: a second request for the same buyer and plan
    /// returns the existing subscription and never creates another customer or subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingBuyer buyer, string productHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string buyerId, CancellationToken cancellationToken);
}
