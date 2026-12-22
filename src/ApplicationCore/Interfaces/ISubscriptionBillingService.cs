using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription billing capability for eShopOnWeb users, backed by Maxio Advanced Billing.
/// The Maxio customer for a user is keyed by a deterministic reference derived from the user's
/// account name, and subscriptions carry deterministic references per user + plan, so repeated
/// subscribe calls never create duplicate customers or subscriptions.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the plans available for subscription.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures the user has a Maxio customer and enrolls them in the given plan. Idempotent:
    /// if the user already has a live subscription to the plan, that subscription is returned
    /// with <see cref="SubscriptionEnrollmentResult.AlreadyEnrolled"/> set.
    /// </summary>
    Task<SubscriptionEnrollmentResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the user's subscriptions. Returns an empty list when the user has never been
    /// enrolled (no Maxio customer exists yet).
    /// </summary>
    Task<IReadOnlyList<CustomerSubscription>> GetMySubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default);
}