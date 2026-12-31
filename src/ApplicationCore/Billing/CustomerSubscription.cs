using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription, as currently recorded by the billing provider.
/// </summary>
/// <param name="Price">Recurring price this subscription is actually on, which can differ from the plan's current list price.</param>
/// <param name="NextBillingAt">Null when no further billing is scheduled (ended, on hold, or cancelling at period end).</param>
/// <param name="IsCurrent">False once the subscription has ended (canceled, expired, ...).</param>
public record CustomerSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsCurrent,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt);
