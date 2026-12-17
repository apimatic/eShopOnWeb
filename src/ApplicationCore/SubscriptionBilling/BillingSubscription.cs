using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public sealed class BillingSubscription
{
    public long Id { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public long CustomerId { get; init; }
    public long? PlanId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodStartsAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
}
