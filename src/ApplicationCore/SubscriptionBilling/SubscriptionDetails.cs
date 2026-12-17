using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscriptionDetails
{
    public int Id { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public int? ProductId { get; init; }
    public int? PricePointId { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public int? CustomerId { get; init; }
    public string? CustomerReference { get; init; }
    public long BalanceInCents { get; init; }
    public string? Currency { get; init; }
}
