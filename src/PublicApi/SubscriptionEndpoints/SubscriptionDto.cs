using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription held by the authenticated user, as recorded in Maxio (Advanced Billing).
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio subscription state (active, trialing, past_due, canceled, ...).</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>True when the subscription is in a live state.</summary>
    public bool IsLive { get; set; }

    /// <summary>eShopOnWeb-assigned reference for this subscription.</summary>
    public string? Reference { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>Recurring price of the subscribed plan, in cents.</summary>
    public long? PriceInCents { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    /// <summary>
    /// Next billing date — when the next recurring charge is scheduled to be attempted.
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public long BalanceInCents { get; set; }
}