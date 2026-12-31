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
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// The eShopOnWeb user as the billing system needs to know them.
/// </summary>
/// <param name="CustomerReference">Stable, unique key linking the eShopOnWeb user to the billing customer.</param>
public record Subscriber(
    string CustomerReference,
    string Email,
    string FirstName,
    string LastName);

public record BillingCustomer(long Id, string? Reference);

/// <summary>
/// A subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    long? CustomerId,
    string? PlanHandle,
    string? PlanName,
    string State,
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
    /// False once the subscription has permanently ended. Anything else (including on hold,
    /// past due or unpaid) can still bill the customer, so it must block a second sign-up.
    /// </summary>
    public bool IsLive => State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");
}

public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

/// <param name="AlreadySubscribed">True when an existing live subscription was returned instead of creating one.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
