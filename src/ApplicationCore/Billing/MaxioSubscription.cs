using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription (enrollment) in the Maxio billing system.
/// </summary>
public sealed record MaxioSubscription(
    long Id,
    string State,
    string? ProductHandle,
    string? ProductName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);