using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    long CustomerId,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>
    /// True once the subscription is over for good, so the shopper may sign up again.
    /// On-hold and suspended subscriptions can resume, so they do not count as ended.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>
    /// The billing system keeps the old assessment date on ended subscriptions; no further bill is due then.
    /// </summary>
    public DateTimeOffset? NextBillingAt => IsEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;

    public bool IsForPlan(string planHandle) => string.Equals(PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}
