using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>Amount billed every interval, in whole currency units.</summary>
    public decimal Price { get; set; }
    /// <summary>ISO 4217 code.</summary>
    public string? Currency { get; set; }
    /// <summary>Billing frequency together with <see cref="IntervalUnit"/>, e.g. every 1 month.</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>The state in the billing system, e.g. active, past_due or canceled.</summary>
    public string State { get; set; } = string.Empty;
    /// <summary>Null when no further bill is due.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
}
