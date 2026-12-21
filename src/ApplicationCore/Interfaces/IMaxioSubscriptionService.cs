using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing against Maxio Advanced Billing (the billing system of
/// record), scoped to the configured product family. Additive to the existing
/// Catalog → Basket → Order flow; it does not replace it.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the subscribable plans (products of the configured product family,
    /// archived products dropped), walking the provider's pages in full.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the given eShopOnWeb user to the named plan: ensures a Maxio customer
    /// exists for the user (idempotent — a double click never creates two customers or
    /// two subscriptions), enrolls them, and returns the confirmed plan/price/state/
    /// next-billing-date. Re-subscribing to an already-subscribed plan settles against
    /// the existing subscription instead of creating a second one.
    /// </summary>
    /// <param name="userName">The caller's eShopOnWeb username, taken from the JWT — never from the request body.</param>
    /// <param name="planHandle">The plan (Maxio product) handle, validated against the configured family's listing.</param>
    Task<UserSubscriptionInfo> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the caller's subscriptions as Maxio reports them. Reads go to the provider
    /// (the system of record), so the list survives restarts of the app-local claim store.
    /// An empty list means the user has no Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<UserSubscriptionInfo>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}