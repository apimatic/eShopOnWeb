using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Services;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by Maxio Advanced Billing. Additive to the one-time
/// Catalog → Basket → Order commerce: it never reads or writes baskets or orders.
/// All methods take the eShopOnWeb user id (the mapping-store key) and never accept a Maxio
/// customer or subscription id from the caller.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the subscription plans offered by the configured product family
    /// (Maxio:ProductFamilyHandle). Page-walked with a cap; <see cref="SubscriptionPlanListing.Truncated"/>
    /// tells the caller the result was cut short.
    /// </summary>
    Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user (idempotent — a repeated call never creates a
    /// second customer) and enrolls them in the plan, then returns the confirmed subscription:
    /// plan, price, state and next-billing-date. A concurrent duplicate request is refused with
    /// <see cref="Exceptions.DuplicateException"/> (409) while the first is in flight; a completed
    /// subscribe for the same user+plan returns the recorded subscription (idempotent success).
    /// When <paramref name="planHandle"/> is null or blank, the store's default plan is used.
    /// </summary>
    Task<UserSubscriptionInfo> SubscribeAsync(string userId, string? planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the caller's Maxio subscriptions (plan, price, state, next-billing-date), reading the
    /// customer's subscriptions from Maxio. Also settles any unknown-state claim rows it can match
    /// by reference. A user with no mapped Maxio customer has no subscriptions and gets an empty list.
    /// </summary>
    Task<IReadOnlyList<UserSubscriptionInfo>> MySubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}