using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer's enrollment in a plan, as reported by the billing system of record.
/// </summary>
public record PlanSubscription
{
    // Anything not listed here (including states added by the provider later) counts as current, so
    // that an unfamiliar state can never cause a shopper to be billed twice for the same plan.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public long Id { get; init; }
    public long? CustomerId { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? BillingInterval { get; init; }
    public string? BillingIntervalUnit { get; init; }
    public required string State { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }

    /// <summary>False once the subscription has reached the end of its life and may be replaced by a new one.</summary>
    public bool IsCurrent => !_endedStates.Contains(State);

    /// <summary>
    /// True while the provider is still processing the signup: details are incomplete, and the
    /// subscription disappears again if the signup fails.
    /// </summary>
    public bool IsPending => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// When the shopper will next be billed, or null if no further billing is scheduled. The provider
    /// keeps reporting a future assessment date on canceled subscriptions, so the state matters here.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        !IsCurrent || CancelAtEndOfPeriod || string.Equals(State, "on_hold", StringComparison.OrdinalIgnoreCase)
            ? null
            : NextAssessmentAt ?? CurrentPeriodEndsAt;

    public bool IsForPlan(string planHandle) =>
        string.Equals(PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}
