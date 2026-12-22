using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// A subscription belonging to a user, projected to the shape the storefront needs.
/// </summary>
public record UserSubscriptionInfo(
    long Id,
    string State,
    string? Reference,
    long? CustomerId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? TrialStartedAt,
    DateTimeOffset? TrialEndedAt);