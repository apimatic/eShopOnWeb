using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by an external billing system of record.
/// Implementations must be idempotent: enrolling the same customer onto the same
/// plan twice must never create duplicate customers or subscriptions.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the plans (products) available for subscription in the configured catalog.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for the given application user reference, enrolls
    /// them onto the requested plan, and returns the resulting subscription. If the customer
    /// already has a live subscription to that plan, the existing subscription is returned
    /// with <see cref="SubscriptionEnrollmentResult.Created"/> set to false.
    /// </summary>
    Task<SubscriptionEnrollmentResult> EnrollAsync(SubscriptionEnrollmentRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to the billing customer identified by the given
    /// application user reference. Returns an empty list when no such customer exists.
    /// </summary>
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default);
}