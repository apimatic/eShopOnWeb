using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by an external billing system of record
/// (Maxio Advanced Billing). This is an additive capability alongside the
/// one-time commerce flow (Catalog -> Basket -> Order); it does not replace it.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the subscription plans currently offered in the configured product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the authenticated shopper to the given plan, idempotently:
    /// a billing customer is ensured for the shopper (never duplicated) and an
    /// existing subscription to the same plan is returned instead of creating a
    /// second one.
    /// </summary>
    /// <param name="user">The authenticated caller; identity is taken from the token.</param>
    /// <param name="productHandle">Stable handle of the plan to subscribe to.</param>
    Task<SubscriptionResult> SubscribeAsync(ClaimsPrincipal user, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the authenticated shopper's subscriptions. Returns an empty list when
    /// the shopper has no billing customer yet (i.e. has never subscribed).
    /// </summary>
    Task<IReadOnlyList<SubscriptionInfo>> GetMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default);
}