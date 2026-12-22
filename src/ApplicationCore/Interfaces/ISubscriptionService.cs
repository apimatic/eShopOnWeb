using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, backed by an external billing system of record.
/// </summary>
/// <remarks>
/// This is a parallel capability to the one-time basket/order flow: it neither reads from nor
/// writes to the catalogue, basket or order aggregates. All subscription state lives in the
/// billing system; the app never persists it locally.
/// </remarks>
public interface ISubscriptionService
{
    /// <summary>Lists the plans currently offered by the configured billing catalog.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing-system customer exists for <paramref name="customer"/> and enrolls them
    /// in the requested plan.
    /// </summary>
    /// <remarks>
    /// Idempotent: calling this repeatedly for the same user and plan returns the existing
    /// enrolment rather than creating duplicates.
    /// </remarks>
    /// <param name="customer">The app user to enrol.</param>
    /// <param name="planHandle">
    /// Handle of the plan to subscribe to. When null or empty, the first plan offered by the
    /// configured catalog is used.
    /// </param>
    Task<Subscription> SubscribeAsync(BillingCustomer customer, string? planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription held by <paramref name="customer"/>.</summary>
    Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);
}