using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A Maxio subscription, flattened for consumption by the API layer.
/// </summary>
public class MaxioSubscription
{
    public long Id { get; set; }

    /// <summary>
    /// Maxio subscription state, e.g. "active", "past_due", "canceled", "expired".
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Handle of the subscribed plan (Maxio product handle).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Name of the subscribed plan (Maxio product name).</summary>
    public string? PlanName { get; set; }

    /// <summary>Recurring amount of the subscription in cents (Maxio product_price_in_cents).</summary>
    public long? PriceInCents { get; set; }

    public string? Currency { get; set; }

    /// <summary>
    /// When Maxio will next bill/renew this subscription (Maxio next_assessment_at).
    /// Diverges from the period end if a renewal payment must be retried.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>True when cancellation has been scheduled for the end of the current period.</summary>
    public bool CancelAtEndOfPeriod { get; set; }
}