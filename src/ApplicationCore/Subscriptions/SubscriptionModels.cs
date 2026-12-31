using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan that can be subscribed to. The billing system is the source of truth.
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
/// The eShopOnWeb user who is subscribing.
/// </summary>
/// <param name="Reference">Stable identifier that links the user to their billing customer.</param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);

/// <summary>
/// The billing system's record of a <see cref="Subscriber"/>.
/// </summary>
public record BillingCustomer(long Id, string Reference);

/// <summary>
/// A customer's enrollment in a plan.
/// </summary>
public record CustomerSubscription(
    long Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string Currency,
    int Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? Reference)
{
    /// <summary>
    /// True once the subscription has reached the end of its life, so subscribing again is legitimate.
    /// A paused ("on_hold") or delinquent subscription is not ended: creating another would double bill.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>True while the billing system is still working on it; dates may not be filled in yet.</summary>
    public bool IsSettling => State is "pending" or "assessing";
}

public record SubscribeResult(CustomerSubscription Subscription, bool Created);
