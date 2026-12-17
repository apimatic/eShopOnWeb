using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Billing;

public sealed class BillingSubscription
{
    public int Id { get; init; }
    public string? Reference { get; init; }
    public int CustomerId { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
