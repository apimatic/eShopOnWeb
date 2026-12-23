using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A recurring plan a shopper can subscribe to.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>The signed-in shopper, as known to the store.</summary>
public record Shopper(string UserName, string Email);

/// <summary>The billing system's record of a shopper.</summary>
public record BillingCustomer(int Id, string Reference);

/// <summary>A shopper's enrolment in a plan, as held by the billing system.</summary>
public record Subscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// True once the subscription is finished for good. Every other state (including past due
    /// or on hold) still counts as subscribed, so it must not be duplicated.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>When the shopper will next be billed, or null if no further charge is scheduled.</summary>
    public DateTimeOffset? NextBillingAt => IsEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(int CustomerId, string PlanHandle, string Reference);

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper was already subscribed and nothing new was enrolled.</param>
public record SubscribeResult(Subscription Subscription, bool Created);
