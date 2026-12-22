using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing orchestration for eShopOnWeb, with Maxio Advanced
/// Billing as the system of record. Responsibilities:
///  - listing the subscription plans offered by the configured Maxio product family,
///  - idempotently provisioning the caller's Maxio customer and enrolling them
///    in a plan, and
///  - listing the caller's subscriptions.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscription plans (products of the configured product family),
    /// ordered by price then name.
    /// </summary>
    Task<IReadOnlyList<MaxioPlanInfo>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user and enrolls them in the
    /// plan identified by <paramref name="planHandle"/>. Idempotent: repeated
    /// calls never create duplicate customers or subscriptions — an existing
    /// live subscription to the same plan is returned as-is.
    /// </summary>
    Task<MaxioSubscriptionInfo> SubscribeAsync(MaxioUserProfile user, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the user's subscriptions, newest first. Returns an empty list when
    /// the user has no Maxio customer yet (i.e. has never subscribed).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscriptionInfo>> GetSubscriptionsAsync(MaxioUserProfile user, CancellationToken cancellationToken = default);
}