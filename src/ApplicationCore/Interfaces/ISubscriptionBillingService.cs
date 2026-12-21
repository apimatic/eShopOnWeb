using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription operations against the billing system of record (Maxio
/// Advanced Billing). Deliberately separate from the one-time-order flow.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the active recurring plans in the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for the user and subscribes them to the plan.
    /// Repeating the same request returns the existing live subscription instead of
    /// creating a second one.
    /// </summary>
    Task<SubscriptionSnapshot> SubscribeAsync(SubscriptionCustomer customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions belonging to the billing customer for the user.</summary>
    Task<IReadOnlyList<SubscriptionSnapshot>> GetSubscriptionsAsync(string userReference, CancellationToken cancellationToken = default);
}
