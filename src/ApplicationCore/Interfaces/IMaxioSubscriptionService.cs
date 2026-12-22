using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by Maxio Advanced Billing (the billing system of
/// record). This is an additive capability alongside the one-time Catalog → Basket → Order
/// commerce flow; it never replaces it.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the subscribable plans (products) in the configured Maxio product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Idempotently subscribes the user to a plan: ensures a Maxio customer exists for the
    /// user (keyed on the user's stable eShopOnWeb username), then enrolls them in the plan.
    /// Calling this twice for the same user/plan never creates a second customer or
    /// subscription — the second call returns the existing enrollment.
    /// </summary>
    /// <param name="signupInfo">Identity of the authenticated user.</param>
    /// <param name="planHandle">Maxio product handle of the plan to subscribe to.</param>
    Task<UserSubscription> SubscribeAsync(SubscriptionSignupInfo signupInfo, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions recorded for the user in Maxio (all states, including
    /// canceled/expired). Returns an empty list when the user has no Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(SubscriptionSignupInfo signupInfo, CancellationToken cancellationToken = default);
}