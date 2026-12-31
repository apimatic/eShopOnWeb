using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }

    /// <summary>The amount charged every <see cref="Interval"/> <see cref="IntervalUnit"/>s.</summary>
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }

    /// <summary>"month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>The state reported by the billing system, such as "active", "past_due" or "canceled".</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Null when no further billing is scheduled, as for a canceled subscription.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    /// <summary>True when the subscription will end instead of renew.</summary>
    public bool CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
