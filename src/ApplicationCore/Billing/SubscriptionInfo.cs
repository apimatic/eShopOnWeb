using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class SubscriptionInfo
{
    public int Id { get; init; }
    public int CustomerId { get; init; }
    public string? CustomerReference { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public string? PaymentCollectionMethod { get; init; }
}
