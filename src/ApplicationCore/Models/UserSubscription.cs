using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public sealed class UserSubscription
{
    public long Id { get; init; }
    public string? Reference { get; init; }
    public long? CustomerId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}
