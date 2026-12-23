using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    /// <summary>The subscription's id at the billing provider.</summary>
    public int Id { get; set; }
    public string? Reference { get; set; }

    /// <summary>The billing provider's own state value (e.g. <c>active</c>), passed through unchanged.</summary>
    public string State { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }

    /// <summary>How the provider collects payment, e.g. <c>remittance</c> (billed by invoice) or <c>automatic</c>.</summary>
    public string? PaymentCollectionMethod { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>When the next charge is due; null when the provider has not scheduled one.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
