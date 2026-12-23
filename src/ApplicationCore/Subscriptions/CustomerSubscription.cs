using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as recorded by the billing system, which is the system of record.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string PlanHandle,
    string PlanName,
    string ProductFamilyHandle,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    // End-of-life states. Every other state (including ones added in the future) is treated as
    // still running, so that we never enroll someone who may already be being billed.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public bool IsLive => !EndedStates.Contains(State);

    /// <summary>
    /// When the customer will next be billed, or null if no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingAt =>
        !IsLive || CancelAtEndOfPeriod || string.Equals(State, "on_hold", StringComparison.OrdinalIgnoreCase)
            ? null
            : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
