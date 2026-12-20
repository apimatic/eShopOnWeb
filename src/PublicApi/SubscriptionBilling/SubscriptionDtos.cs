using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>A subscribable Maxio product from the configured product family.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public decimal InitialCharge { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

/// <summary>Subscription details confirmed back from Maxio (the billing system of record).</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public int CustomerId { get; set; }

    /// <summary>True when an existing subscription was returned instead of creating a new one.</summary>
    public bool AlreadySubscribed { get; set; }
}
