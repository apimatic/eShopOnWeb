using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer's enrollment in a plan, as reported by the billing system of record.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    // States from which a subscription no longer bills and the shopper may legitimately sign up again.
    // Everything else (including past_due, unpaid and on_hold) still occupies the plan.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    /// <summary>True while the billing system is still creating the subscription.</summary>
    public bool IsPending => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    public bool HasEnded => _endedStates.Contains(State);
}
