using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription as reported by the billing system of record.
/// </summary>
/// <param name="Id">The billing system's subscription id.</param>
/// <param name="Reference">The application-supplied subscription reference (reconciliation key).</param>
/// <param name="CustomerId">The billing system's id of the owning customer, when reported.</param>
/// <param name="State">Lifecycle state exactly as the billing system reports it (e.g. "active", "past_due").</param>
/// <param name="PriceInCents">The recurring amount this subscription is billed, in integer cents.</param>
/// <param name="NextBillingAt">When the next charge will be attempted.</param>
/// <param name="CurrentPeriodEndsAt">End of the current billing period.</param>
public sealed record BillingSubscription(
    int Id,
    string? Reference,
    int? CustomerId,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);
