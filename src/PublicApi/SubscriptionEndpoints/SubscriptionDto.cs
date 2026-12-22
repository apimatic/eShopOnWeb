using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    /// <summary>
    /// Billing-system identifier of the subscription.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Lifecycle state, e.g. "active", "trialing", "past_due", "canceled".
    /// </summary>
    public string State { get; set; } = string.Empty;

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>
    /// Recurring price in the smallest currency unit (cents).
    /// </summary>
    public long PriceInCents { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    /// <summary>
    /// Next scheduled billing date (end of the current billing period), when known.
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>
    /// Billing-system customer reference tying the subscription back to the eShopOnWeb user.
    /// </summary>
    public string? CustomerReference { get; set; }
}