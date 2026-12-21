using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>An available subscribable plan from the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceCents { get; set; }
    public decimal Price => PriceCents / 100m;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public bool RequiresPaymentMethod { get; set; }
}

/// <summary>A subscription as surfaced to its owner. Maxio remains the system of record.</summary>
public sealed class SubscriptionDto
{
    public long Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceCents { get; set; }
    public decimal Price => PriceCents / 100m;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
}
