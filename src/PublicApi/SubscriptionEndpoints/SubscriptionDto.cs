using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A Maxio subscription as confirmed back to the caller: the plan, its price, the state,
/// and the next billing date (Maxio's <c>current_period_ends_at</c> — when the next regularly
/// scheduled charge will be attempted).
/// </summary>
public class SubscriptionDto
{
    /// <summary>The Maxio subscription id.</summary>
    public int? Id { get; set; }

    /// <summary>The app-supplied deterministic reference stored on the Maxio subscription.</summary>
    public string? Reference { get; set; }

    /// <summary>The subscribed plan's Maxio product handle.</summary>
    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Subscribed price in cents (product_price_in_cents).</summary>
    public long? PriceInCents { get; set; }

    /// <summary>Subscription state wire value ("active", "pending", ...).</summary>
    public string? State { get; set; }

    /// <summary>Next billing date — Maxio current_period_ends_at.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
}