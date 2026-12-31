using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription held by a shopper, as reported by the billing system.
/// </summary>
public record CustomerSubscription
{
    // States from which a subscription no longer bills. Every other state - including past_due, unpaid, suspended and
    // on_hold, which can all resume billing - still counts as holding the plan, so subscribing again must not duplicate it.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public required long Id { get; init; }

    /// <summary>Our own unique key for the subscription; null if it was not created by eShopOnWeb.</summary>
    public string? Reference { get; init; }
    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>The billing system is still setting the subscription up; dates and final state are not known yet.</summary>
    public bool IsPending => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>When the shopper will next be billed; null if no further billing is due.</summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
