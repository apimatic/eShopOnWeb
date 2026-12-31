using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>
    /// The state in the billing system, for example "active", "past_due" or "canceled"
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>
    /// True once the subscription is over and the plan can be subscribed to again
    /// </summary>
    public bool IsEnded { get; set; }

    /// <summary>
    /// Null when no further charge is scheduled
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
