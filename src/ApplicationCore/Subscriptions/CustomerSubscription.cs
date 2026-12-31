using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as currently reported by the billing system.
/// </summary>
/// <param name="NextBillingDate">When the next charge is due; null when no further charge is scheduled.</param>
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
    bool CancelAtEndOfPeriod);
