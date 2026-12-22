using System;
using System.Threading;
using System.Collections.Generic;
using System.Threading.Tasks;

using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by Maxio Advanced Billing (the billing system
/// of record). This is an additive, parallel capability to the one-time
/// Catalog → Basket → Order commerce flow; it does not replace it.
/// </summary>
/// <remarks>
/// Maxio is the single source of truth for subscription state. The eShopOnWeb user id is
/// encoded into the Maxio customer/subscription <c>reference</c> values, so no local
/// persistence of the userId ↔ subscription mapping is required.
/// </remarks>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the subscription plans (Maxio products) available for subscription in the
    /// configured product family (<c>Maxio:ProductFamilyHandle</c>).
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Idempotently ensures a Maxio customer exists for the user, enrolls them in the
    /// requested plan, and returns the resulting subscription. A repeated call for the
    /// same user and plan never creates a second customer or subscription; the existing
    /// non-terminal subscription is returned instead.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(SubscriptionSignup signup, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions (any state) for the user's Maxio customer. Returns an
    /// empty list when no Maxio customer exists yet for the user.
    /// </summary>
    Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}