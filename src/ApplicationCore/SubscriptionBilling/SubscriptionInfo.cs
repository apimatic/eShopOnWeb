using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscriptionInfo
{
    public int Id { get; set; }
    public int? ProductId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public int? CustomerId { get; set; }
    public string? CustomerReference { get; set; }
}
