using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered for sale, as defined in the billing system.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    long? SetupFeeInCents = null,
    long? TrialPriceInCents = null,
    int? TrialInterval = null,
    string? TrialIntervalUnit = null);

/// <summary>
/// The eShopOnWeb user on whose behalf a billing operation runs.
/// </summary>
public record SubscriberIdentity(string UserName, string Email);

public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

/// <summary>
/// A request to enroll an existing billing customer on a plan.
/// </summary>
/// <param name="Reference">Unique per enrollment; the billing system refuses to use it twice.</param>
public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    /// <summary>
    /// False once the subscription has reached a terminal state. Anything else (including
    /// past due, on hold or a state introduced later) still counts, so it blocks a second enrollment.
    /// </summary>
    public bool IsLive => State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");
}

/// <param name="Created">False when the user already held a live subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
