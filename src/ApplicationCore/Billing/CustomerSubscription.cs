using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A shopper's subscription as the billing system reports it.</summary>
/// <param name="State">The billing system's own state name, e.g. "active".</param>
/// <param name="IsEnded">True when the subscription is over and will not bill again.</param>
/// <param name="NextBillingAt">When the next charge is due; null when no further charge is expected.</param>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsEnded,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt);
