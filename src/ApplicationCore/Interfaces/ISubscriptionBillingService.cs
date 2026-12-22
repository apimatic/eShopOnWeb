using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing: browsable plans, enrollment, and the
/// caller's subscription list. Implemented against Maxio Advanced Billing,
/// which is the billing system of record.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the plans available for subscription (the products of the
    /// configured product family, excluding archived ones).
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="userName"/> and
    /// enrolls them in the given plan. Idempotent: calling this repeatedly for
    /// the same user and plan never creates a second customer or a second live
    /// subscription — an existing live subscription is returned instead.
    /// </summary>
    /// <param name="userName">The authenticated user's name (their account identity).</param>
    /// <param name="productHandle">The plan (product) handle to subscribe to.</param>
    /// <exception cref="SubscriptionPlanNotFoundException">The plan handle is not one of the available plans.</exception>
    Task<UserSubscriptionResult> SubscribeAsync(string userName, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the subscriptions belonging to <paramref name="userName"/> (any
    /// state, newest first). Returns an empty list when the user has no billing
    /// customer yet.
    /// </summary>
    Task<IReadOnlyList<UserSubscriptionInfo>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}