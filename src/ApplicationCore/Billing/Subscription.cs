using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as reported by the billing system of record.
/// </summary>
public record Subscription
{
    // Any state not listed here (including ones added later) counts as current, so that an
    // unrecognised state can never lead to a shopper being enrolled, and billed, twice.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    public long Id { get; init; }
    public string? Reference { get; init; }
    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>The recurring price of this subscription, which can differ from the plan's current price.</summary>
    public decimal Price { get; init; }

    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    /// <summary>When the billing system will next attempt to collect, before considering <see cref="State"/>.</summary>
    public DateTimeOffset? NextAssessmentAt { get; init; }

    public bool CancelAtEndOfPeriod { get; init; }

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>True while the billing system is still creating the subscription, which may yet fail.</summary>
    public bool IsPending => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The next date the shopper will be billed, or null when no further billing is scheduled. The billing
    /// system keeps reporting dates for canceled and paused subscriptions, so the state has to be considered.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || string.Equals(State, "on_hold", StringComparison.OrdinalIgnoreCase)
            ? null
            : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
