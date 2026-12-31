using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as the billing system needs to know them.
/// <paramref name="Reference"/> is the stable key that links the user to exactly one billing customer.
/// </summary>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);

public record BillingCustomer(long Id, string Reference);

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

public record CustomerSubscription(
    long Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>
    /// True once the subscription has reached a terminal state, so the same plan may be bought again.
    /// Every other state (including past_due, on_hold, suspended and states added in the future)
    /// counts as an existing subscription, so that nobody is ever enrolled twice by mistake.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}

/// <param name="Subscription">The subscription the user now holds.</param>
/// <param name="Created">False when the user already held this plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
