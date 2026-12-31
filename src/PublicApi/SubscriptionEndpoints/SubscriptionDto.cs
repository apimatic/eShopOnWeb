using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>Maxio subscription state, e.g. "active", "past_due" or "canceled".</summary>
    public string State { get; set; } = string.Empty;
    /// <summary>Null when no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
