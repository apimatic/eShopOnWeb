using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    long BalanceInCents,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// True once the subscription has reached an end-of-life state, after which the same plan can be
    /// subscribed to again. Every other state (including past due and on hold) still counts as subscribed.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>
    /// When the customer will next be billed, or null if no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}
