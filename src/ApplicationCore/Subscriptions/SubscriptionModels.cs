using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    long? InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// A shopper's subscription as recorded by the billing system.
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
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>
    /// True once the subscription has reached the end of its life, so the shopper may subscribe again.
    /// "on_hold" and the dunning states are deliberately not included: those subscriptions can resume.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    public DateTimeOffset? NextBillingAt => IsEnded ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

/// <summary>
/// The billing system's record of an eShopOnWeb user.
/// </summary>
public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(string CustomerReference, string PlanHandle, string Reference);

/// <summary>
/// The authenticated eShopOnWeb user who is subscribing.
/// </summary>
public record Subscriber(string UserName, string Email);

/// <param name="Subscription">The subscription the shopper now holds.</param>
/// <param name="Created">False when the shopper already held it, so nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
