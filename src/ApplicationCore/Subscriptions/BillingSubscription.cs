using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as recorded by the billing system of record.
/// </summary>
public record BillingSubscription(
    long Id,
    long CustomerId,
    string State,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? PaymentCollectionMethod,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    /// <summary>
    /// True when the subscription is over, so the shopper may sign up for the same plan again.
    /// States such as past_due, unpaid, on_hold or suspended are recoverable and therefore
    /// still count as an existing subscription.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    public DateTimeOffset? NextBillingAt =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

/// <param name="Subscription">The subscription the shopper now holds for the requested plan.</param>
/// <param name="Created">False when an existing subscription was returned instead of creating one.</param>
public record SubscribeResult(BillingSubscription Subscription, bool Created);
