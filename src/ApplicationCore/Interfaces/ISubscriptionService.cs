using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring subscriptions. Failures surface as <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Enrolls the shopper in a plan. Idempotent: a shopper has at most one running subscription per plan,
    /// however often and however concurrently this is called.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string? userName, string? planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string? userName, CancellationToken cancellationToken);
}
