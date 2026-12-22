using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription held by the authenticated user, as exposed by the subscriptions endpoints.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Numeric id of the subscription in Maxio.</summary>
    public long Id { get; set; }

    /// <summary>
    /// Subscription state using the Maxio state vocabulary (active, trialing, past_due,
    /// canceled, ...).
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Display name of the subscribed plan.</summary>
    public string? PlanName { get; set; }

    /// <summary>Stable API handle of the subscribed plan.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Recurring price in the minor units of the site currency (cents).</summary>
    public long? PriceInCents { get; set; }

    /// <summary>Numeric billing interval (e.g. 1).</summary>
    public int? Interval { get; set; }

    /// <summary>Billing interval unit ("month" or "day").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>
    /// Date/time of the next regularly scheduled charge attempt (Maxio's
    /// current_period_ends_at).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>Currency code of the subscription (e.g. USD).</summary>
    public string? Currency { get; set; }
}