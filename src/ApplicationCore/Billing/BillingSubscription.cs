using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription as currently reported by the billing system.
/// </summary>
public record BillingSubscription
{
    // End-of-life states in which the subscription will never bill again. "on_hold" and "suspended" are deliberately
    // absent: those subscriptions are expected to resume, so they still count as the shopper's subscription.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    // States that are not over, but in which billing is stopped.
    private static readonly HashSet<string> _pausedStates =
        new(StringComparer.OrdinalIgnoreCase) { "on_hold", "suspended" };

    public required long Id { get; init; }
    public string? Reference { get; init; }
    public required string State { get; init; }
    public long? PlanId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// When the billing system is next scheduled to assess the subscription. It keeps reporting a date after
    /// cancellation, so use <see cref="NextBillingDate"/> for anything shown to a shopper.
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; init; }

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>
    /// The date the shopper will next be billed, or null when no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || _pausedStates.Contains(State)
            ? null
            : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
