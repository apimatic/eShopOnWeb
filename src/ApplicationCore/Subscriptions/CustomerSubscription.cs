using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's enrollment in a plan, as reported by the billing system.
/// </summary>
public record CustomerSubscription
{
    // Only these states mean the enrollment is over. Everything else (including past_due, unpaid and on_hold)
    // is still a running relationship, and subscribing again on top of it would bill the shopper twice.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public long Id { get; init; }
    /// <summary>Unique key assigned by this application when the subscription was created.</summary>
    public string? Reference { get; init; }
    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>True during the moments in which the billing system is still processing the signup.</summary>
    public bool IsPending => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>
    /// When the shopper will next be billed, or null when no further renewal will happen. The billing system
    /// keeps reporting the old assessment date on canceled subscriptions, so it can't be passed through as is.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
