using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring subscription billing. The user name always comes from the authenticated caller.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanList> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the user to a plan, creating the billing customer on first use. Safe to repeat: while the
    /// user has a live subscription to the plan, that subscription is returned instead of a second one.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    Task<UserSubscriptionList> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
