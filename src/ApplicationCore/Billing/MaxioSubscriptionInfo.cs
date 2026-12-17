using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class MaxioSubscriptionInfo
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string? CustomerReference { get; init; }
    public long ProductId { get; init; }
    public string ProductHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public int PriceInCents { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public string State { get; init; } = string.Empty;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartsAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public string? Reference { get; init; }
}
