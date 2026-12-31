using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// An eShopOnWeb shopper, as far as billing needs to know about one.
/// </summary>
public record Subscriber(string UserName, string Email);

/// <summary>
/// A recurring plan offered in the configured billing catalog.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// A subscription as recorded by the billing system of record.
/// </summary>
public record BillingSubscription(
    long Id,
    long CustomerId,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? Reference)
{
    /// <summary>
    /// True once the subscription can no longer bill again without being recreated or reactivated.
    /// Anything else (including on hold, past due, or a state we don't recognise) still counts as
    /// "subscribed", so that we never enrol somebody twice.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    public DateTimeOffset? NextBillingAt =>
        IsEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper was already subscribed and nothing new was created.</param>
public record SubscribeResult(BillingSubscription Subscription, bool Created);
