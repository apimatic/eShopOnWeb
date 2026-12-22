using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The authenticated user's enrollment in a plan, as recorded by Maxio.
/// </summary>
public class SubscriptionDto
{
    public int Id { get; set; }

    /// <summary>Maxio subscription state (e.g. active, trialing, past_due, canceled).</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Handle of the subscribed plan (Maxio product handle); null for subscriptions not tied to a product.</summary>
    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring price of the subscription in cents.</summary>
    public int PriceInCents { get; set; }

    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>The next regularly scheduled billing date (Maxio current_period_ends_at).</summary>
    public DateTime? NextBillingDate { get; set; }

    public DateTime? CreatedAt { get; set; }
    public DateTime? ActivatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
}