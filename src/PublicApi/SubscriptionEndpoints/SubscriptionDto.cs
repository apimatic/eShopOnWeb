using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    /// <summary>How Maxio collects payment: <c>remittance</c>/<c>invoice</c> (invoiced, no card on file) or <c>automatic</c>.</summary>
    public string? PaymentCollectionMethod { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    /// <summary>When the next regularly scheduled charge occurs (end of the current billing period).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    /// <summary>When Maxio will next try to assess/charge (differs from NextBillingAt after a failed renewal).</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
