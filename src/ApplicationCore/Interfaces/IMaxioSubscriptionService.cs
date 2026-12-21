using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription catalog and enrollment operations backed by Maxio Advanced Billing.
/// </summary>
public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);
}
