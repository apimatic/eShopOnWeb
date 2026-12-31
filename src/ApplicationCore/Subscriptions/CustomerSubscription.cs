using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's enrolment in a plan, as currently held by the billing system.
/// </summary>
/// <param name="Price">The recurring price this subscription is billed at, which can differ from the plan's current price.</param>
/// <param name="State">The billing system's state, e.g. "active", "past_due" or "canceled".</param>
/// <param name="NextBillingDate">Null when no further billing is scheduled (ended, or cancelling at period end).</param>
public record CustomerSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt);
