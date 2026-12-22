using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A caller's subscription (Maxio subscription), projected for the shopper-facing API.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio subscription state, e.g. active, trialing, past_due, canceled.</summary>
    public string State { get; set; } = string.Empty;

    public long? ProductId { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }

    /// <summary>Recurring price in cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price formatted for display, e.g. "$299.00".</summary>
    public string Price { get; set; } = string.Empty;

    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>When payment will next be attempted (tracks the period end, diverges on retries).</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    /// <summary>The next billing date for display: the end of the current period.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }

    /// <summary>Outstanding balance in cents.</summary>
    public long BalanceInCents { get; set; }

    public string? Currency { get; set; }
    public string? CustomerReference { get; set; }
}