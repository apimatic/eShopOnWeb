using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A customer's enrollment in a plan, as reported by the billing system of record.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    // Terminal states only. on_hold and suspended subscriptions can resume, and an unrecognized state is
    // treated as current, so that we never enroll (and bill) somebody a second time.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>
    /// True while signup is still being processed, before the outcome and billing dates are known.
    /// </summary>
    public bool IsBeingCreated => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// When the customer will next be billed, or null when no further billing is due.
    /// </summary>
    public DateTimeOffset? NextBillingDate => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}
