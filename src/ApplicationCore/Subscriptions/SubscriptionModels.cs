using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan that shoppers can subscribe to, as defined in the billing system.
/// </summary>
public record SubscriptionPlan(
    int Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// The billing system's record of a shopper.
/// </summary>
public record BillingCustomer(int Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

/// <summary>
/// A shopper's enrollment in a plan, as reported by the billing system.
/// </summary>
public record CustomerSubscription(
    int Id,
    string State,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    string? ProductFamilyHandle,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>
    /// True once the subscription can no longer bill or be resumed, so the shopper may subscribe again.
    /// Any other state (including on hold, past due and states added later) still counts as subscribed.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

public record NewSubscription(int CustomerId, SubscriptionPlan Plan, string Reference);

/// <summary>
/// The eShopOnWeb user who is subscribing.
/// </summary>
public record Subscriber(string UserName, string? Email);

/// <param name="Created">False when the shopper already held a subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
