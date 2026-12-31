using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A shopper's subscription, as the billing system of record reports it.</summary>
/// <param name="HasEnded">True when the subscription is over for good, so the plan can be subscribed to again.</param>
/// <param name="NextBillingDate">When the next charge is due; null once the subscription has ended.</param>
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
    bool HasEnded,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt);
