using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's enrolment in a plan, as reported by the billing system of record.
/// </summary>
/// <param name="Price">The recurring price this subscription is actually on, which may differ from the plan's current price.</param>
/// <param name="NextBillingDate">Null when no further charge is scheduled (ended, or cancelling at period end).</param>
public record UserSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt);
