using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing against Maxio Advanced Billing (the billing system of record).
/// Additive to the catalog/basket/order flow. All calls are scoped to one authenticated eShopOnWeb
/// user, identified by their stable username (the JWT's name claim).
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the subscribable plans: the products of the configured Maxio product family, with their price points.</summary>
    Task<IReadOnlyList<SubscriptionPlanInfo>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user (idempotently) and enrolls them in the plan.
    /// A repeated request for the same user+plan never creates a second customer or subscription.
    /// </summary>
    Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string username,
        string? productHandle,
        string? productPricePointHandle = null,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the user's subscriptions as held by Maxio (empty when the user has no customer yet).</summary>
    Task<IReadOnlyList<SubscriptionInfo>> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default);
}