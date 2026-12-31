using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's enrollment in a plan, as recorded by the billing system.
/// </summary>
public record CustomerSubscription
{
    // End-of-life states a subscription does not come back from on its own. Everything else, including
    // problem states such as past_due, still counts as an enrollment: subscribing again must not be a way
    // around an unpaid balance. States unknown to this list are treated as enrolled for the same reason.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    public long Id { get; init; }
    public required string State { get; init; }

    /// <summary>Null when the billing system has no plan associated with the subscription.</summary>
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    public bool HasEnded => _endedStates.Contains(State);

    /// <summary>
    /// When the shopper will next be billed, or null when no further billing is scheduled. The billing system
    /// keeps reporting assessment dates for subscriptions that will not renew, so those are filtered out here.
    /// </summary>
    public DateTimeOffset? NextBillingAt =>
        HasEnded || CancelAtEndOfPeriod || string.Equals(State, "on_hold", StringComparison.OrdinalIgnoreCase)
            ? null
            : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
