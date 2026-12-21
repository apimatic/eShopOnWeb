using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription operations backed by Maxio Advanced Billing.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>Lists the non-archived plans in the configured Maxio product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user and enrolls that customer
    /// in the requested plan. Repeated calls for the same user and plan return the same
    /// Maxio subscription instead of creating a second one.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(SubscriptionCustomer customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists all Maxio subscriptions belonging to the eShopOnWeb user.</summary>
    Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}
