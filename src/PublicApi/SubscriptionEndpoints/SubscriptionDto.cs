using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A customer's subscription to a plan in Maxio.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>
    /// Maxio subscription state (e.g. active, trialing, past_due, canceled).
    /// </summary>
    public string State { get; set; } = string.Empty;

    public string? Reference { get; set; }

    public long? CustomerId { get; set; }

    /// <summary>
    /// Handle of the plan (Maxio product) this subscription belongs to.
    /// </summary>
    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    /// <summary>
    /// Recurring amount of the plan currently subscribed to, in cents.
    /// </summary>
    public long PriceInCents { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public string? Currency { get; set; }

    /// <summary>
    /// When the next payment attempt is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>
    /// Current outstanding balance in cents.
    /// </summary>
    public long BalanceInCents { get; set; }

    public bool CancelAtEndOfPeriod { get; set; }

    public string? CancellationMessage { get; set; }
}