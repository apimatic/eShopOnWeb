using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public class BillingSubscription
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Reference { get; set; }
}
