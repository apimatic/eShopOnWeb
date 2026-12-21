using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription in Maxio Advanced Billing.
/// </summary>
public class MaxioSubscription
{
    public long Id { get; set; }

    /// <summary>
    /// Subscription state, e.g. "active", "trialing", "pending", "past_due", "canceled", "expired".
    /// </summary>
    public string State { get; set; } = string.Empty;

    public string? ProductHandle { get; set; }

    public string? ProductName { get; set; }

    /// <summary>Recurring amount of the product currently subscribed, in cents.</summary>
    public long? ProductPriceInCents { get; set; }

    /// <summary>Timestamp of the next regularly scheduled attempted charge, if known.</summary>
    public DateTime? CurrentPeriodEndsAt { get; set; }

    /// <summary>
    /// Timestamp indicating when capture of payment will be tried or retried. Usually tracks
    /// <see cref="CurrentPeriodEndsAt"/>, but diverges when a renewal payment must be retried.
    /// </summary>
    public DateTime? NextAssessmentAt { get; set; }

    public DateTime? CreatedAt { get; set; }

    public DateTime? ActivatedAt { get; set; }
}