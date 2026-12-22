using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing: browsing plans, enrolling a user and listing
/// the user's subscriptions. The billing system of record is pluggable
/// (Maxio Advanced Billing in this solution).
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the plans available for subscription in the configured product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing-system customer exists for the user and enrolls them in a plan.
    /// Idempotent: repeating the call for the same user + plan returns the existing
    /// subscription instead of creating duplicates.
    /// </summary>
    Task<SubscriptionDetails> SubscribeAsync(SubscriptionRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to the given user. Returns an empty list
    /// when the user has no billing-system customer yet.
    /// </summary>
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken = default);
}