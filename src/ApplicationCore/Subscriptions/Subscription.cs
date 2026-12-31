using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A user's enrolment in a plan, as reported by the billing system.
/// </summary>
/// <param name="NextBillingAt">Null when no further charge is scheduled (ended or ending subscriptions).</param>
public record Subscription(
    long Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt)
{
    // Every other state (including ones added later) counts as still enrolled: wrongly reporting an existing
    // enrolment is recoverable, whereas wrongly creating a second one bills the user twice.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool HasEnded => IsEndedState(State);

    /// <summary>
    /// True while the billing system is still processing the signup: price and dates are not final, and the signup
    /// may yet fail.
    /// </summary>
    public bool IsPending => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    public static bool IsEndedState(string state) => EndedStates.Contains(state);
}
