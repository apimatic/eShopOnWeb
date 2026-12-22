using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing against Maxio Advanced Billing (the billing system of
/// record). Additive to the catalog/basket/order flow — it never touches it. The caller's
/// identity is the eShopOnWeb username from the JWT; Maxio customers are keyed by an
/// app-generated reference derived from it, so enrollment is idempotent per user.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the plans and add-on components of the configured product family, resolved
    /// fresh from Maxio.
    /// </summary>
    Task<MaxioPlansInfo> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for <paramref name="username"/> and subscribes them
    /// to a plan (optionally with add-on components). Idempotent: a repeat call for the
    /// same user and plan returns the existing subscription instead of creating a second
    /// one. <paramref name="planHandle"/> null selects the family's first available plan.
    /// Plan and component handles are validated against freshly fetched family lists
    /// before any write.
    /// </summary>
    Task<MaxioSubscriptionInfo> SubscribeAsync(
        string username,
        string? planHandle,
        IReadOnlyList<MaxioComponentSelection>? components,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the caller's subscriptions from Maxio (the source of record). Empty when no
    /// Maxio customer exists yet for the user.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscriptionInfo>> GetMySubscriptionsAsync(
        string username,
        CancellationToken cancellationToken = default);
}