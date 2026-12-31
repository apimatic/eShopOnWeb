using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>Amount charged every billing interval</summary>
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int? BillingInterval { get; set; }
    /// <summary>"day" or "month"</summary>
    public string? BillingIntervalUnit { get; set; }
    /// <summary>State in the billing system, e.g. "active", "past_due" or "canceled"</summary>
    public string State { get; set; } = string.Empty;
    /// <summary>Null when no further charge is scheduled</summary>
    public DateTimeOffset? NextBillingDate { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}
