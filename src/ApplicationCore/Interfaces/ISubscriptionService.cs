using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Safe to repeat: while a subscription to the plan has not ended, that
    /// subscription is returned instead of a second one being created.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);

    /// <summary>Looks up writes whose outcome was left open and completes or releases their claims.</summary>
    Task SettleOpenClaimsAsync(CancellationToken cancellationToken = default);
}
