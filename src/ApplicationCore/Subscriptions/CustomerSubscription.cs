using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as currently recorded by the billing system of record.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt)
{
    public const string PendingState = "pending";

    // States from which a subscription does not bill again. Every other state (including past_due,
    // on_hold and any state added later) counts as an existing subscription, so an unrecognised
    // state can never cause a shopper to be enrolled, and billed, twice.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>
    /// When the shopper will next be billed, or null when no further billing is due. The billing
    /// system keeps reporting an assessment date for canceled subscriptions, hence the check.
    /// </summary>
    public DateTimeOffset? NextBillingDate => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}
