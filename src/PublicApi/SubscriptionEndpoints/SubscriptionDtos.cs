using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A purchasable plan from the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool? Taxable { get; set; }
}

/// <summary>Live subscription state as reported by Maxio, with our local claim status.</summary>
public sealed class SubscriptionDto
{
    public string Reference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public int? SubscriptionId { get; set; }
    public int? CustomerId { get; set; }
    public string? ClaimStatus { get; set; }
    public bool IsStale { get; set; }
}
