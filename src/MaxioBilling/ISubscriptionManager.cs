using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.MaxioBilling.Models;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Application-facing subscription billing service: plan browsing, idempotent
/// subscription signup, and listing the caller's subscriptions. Maxio Advanced
/// Billing is the system of record; a local user-subscription mapping is kept as
/// an application-side record.
/// </summary>
public interface ISubscriptionManager
{
    /// <summary>
    /// Lists the subscribable plans available in the configured Maxio product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlanInfo>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user (idempotent), then enrolls them in the
    /// given plan. Repeated calls for the same user and plan return the existing active
    /// subscription instead of creating duplicates.
    /// Throws <see cref="PlanNotFoundException"/> when the plan is unknown or archived.
    /// </summary>
    Task<SubscribeOutcome> SubscribeAsync(SubscriptionUserInfo user, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the subscriptions currently held by the user, read live from Maxio.
    /// Returns an empty list when the user has no Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(SubscriptionUserInfo user, CancellationToken cancellationToken = default);
}