using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as reported by the billing system. Plan fields are null for subscriptions
/// that are not tied to a plan. <see cref="NextBillingDate"/> is null when no further charge is scheduled.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// True once the subscription is over and will not resume. Recoverable states (past due, on hold,
    /// suspended...) and states we do not know are deliberately not "ended", so that they block a
    /// duplicate enrollment instead of allowing one.
    /// </summary>
    public bool HasEnded => IsEndedState(State);

    public static bool IsEndedState(string? state) =>
        state is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}
