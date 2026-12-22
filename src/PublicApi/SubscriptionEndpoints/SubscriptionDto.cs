using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A caller's subscription as held by the billing system of record.
/// </summary>
public class SubscriptionDto
{
    public int? Id { get; set; }

    /// <summary>Subscription state wire value (e.g. "active", "past_due", "canceled").</summary>
    public string? State { get; set; }

    /// <summary>End of the current recurring period — when the next regularly scheduled charge is attempted.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public long? PriceInCents { get; set; }

    /// <summary>Recurring amount in whole currency units (PriceInCents / 100).</summary>
    public decimal? Price { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public string? Reference { get; set; }

    public int? CustomerId { get; set; }
}