using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as reported by the billing system of record.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextAssessmentAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    // States after which the billing system never bills the subscription again. Everything else, including
    // on_hold/suspended/past_due and any state added in future, counts as an existing subscription so that
    // subscribing again can never double-bill the shopper.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>When the shopper is billed next; null when no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingDate => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}
