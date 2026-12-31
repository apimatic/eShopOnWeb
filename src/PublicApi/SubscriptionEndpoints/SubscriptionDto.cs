using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }

    /// <summary>What this subscription is billed, which can differ from the current price of the plan.</summary>
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>The state as the billing provider names it, such as active, past_due or canceled.</summary>
    public string? State { get; set; }

    /// <summary>False once the subscription has ended for good.</summary>
    public bool IsLive { get; set; }

    /// <summary>Null when nothing will be billed any more.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
