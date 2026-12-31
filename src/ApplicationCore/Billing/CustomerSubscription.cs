using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A subscription as the billing provider currently reports it.</summary>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingDate,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    // on_hold and suspended are deliberately absent: they can be resumed, so a second subscription would
    // double-bill. A state this list does not know counts as existing for the same reason.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    /// <summary>True when the subscription is over and the shopper may subscribe to the plan afresh.</summary>
    public bool HasEnded => IsEndedState(State);

    public static bool IsEndedState(string? state) => state is not null && _endedStates.Contains(state);
}
