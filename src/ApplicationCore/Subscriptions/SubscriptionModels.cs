using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan that can be subscribed to. The billing system owns the catalog.
/// </summary>
public record SubscriptionPlan(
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
public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record CustomerSubscription(
    long Id,
    string State,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    /// <summary>
    /// True once the subscription is over for good. Anything else (including past_due, on_hold and
    /// unknown future states) still counts, so that we never bill the same plan twice.
    /// </summary>
    public bool IsEnded => _endedStates.Contains(State);
}

/// <summary>
/// The authenticated shopper, as known to eShopOnWeb.
/// </summary>
public record Subscriber(string UserName, string Email)
{
    /// <summary>
    /// Key that links the shopper to their billing customer. It is based on the user name rather than
    /// the Identity user id, because the id is regenerated on every run of the in-memory database.
    /// </summary>
    public string CustomerReference => UserName.Trim().ToLowerInvariant();
}

/// <param name="Created">False when the shopper already had a subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
