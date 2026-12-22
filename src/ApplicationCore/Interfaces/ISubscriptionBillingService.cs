using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing capability backed by an external billing system
/// (Maxio Advanced Billing). eShopOnWeb identities are keyed by the shopper's
/// user name as it appears in the authentication token.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the subscription plans that are currently offered for purchase.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlanInfo>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Idempotently ensures a billing customer exists for the given user and subscribes
    /// them to the requested plan. If the user already holds a live subscription to the
    /// same plan, the existing subscription is returned instead of creating a duplicate.
    /// </summary>
    /// <param name="userKey">Stable identifier of the shopper (user name from the auth token).</param>
    /// <param name="planId">Identifier of the plan in the billing system, when known.</param>
    /// <param name="planHandle">Stable handle of the plan, when known. At least one of
    /// <paramref name="planId"/> or <paramref name="planHandle"/> must be provided.</param>
    Task<SubscriptionInfo> SubscribeAsync(string userKey, long? planId = null, string? planHandle = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions held by the given user in the billing system.
    /// </summary>
    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken = default);
}