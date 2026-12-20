using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A purchasable plan from the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? PricePointHandle { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
}

/// <summary>
/// The state of a shopper's subscription, as reported by Maxio.
/// </summary>
public sealed class SubscriptionDto
{
    public long SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public decimal Price { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public long CustomerId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public bool AlreadySubscribed { get; set; }
}
