using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription, as reported by the billing system.
/// </summary>
public record CustomerSubscription
{
    private const string OnHold = "on_hold";
    private const string Pending = "pending";

    // States a subscription does not come back from by itself. Anything else, including states
    // we don't recognise, counts as current so that we never enroll a shopper twice by mistake.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public required long Id { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// True for the moment in which the billing system is still creating the subscription.
    /// </summary>
    public bool IsPending => string.Equals(State, Pending, StringComparison.OrdinalIgnoreCase);

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>
    /// When the shopper will next be billed, or null when no further billing is scheduled.
    /// (The billing system keeps reporting an assessment date for canceled subscriptions.)
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || string.Equals(State, OnHold, StringComparison.OrdinalIgnoreCase)
            ? null
            : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
