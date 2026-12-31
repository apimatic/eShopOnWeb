using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as seen by billing. <see cref="Reference"/> must be stable for the life of
/// the account: it is the only link between the user and the billing system of record.
/// </summary>
public record Subscriber(string Reference, string Email);

public record BillingCustomer(long Id, string Reference);

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    string? PaymentCollectionMethod)
{
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    /// <summary>
    /// False once the subscription has permanently stopped. Problem and paused states (past_due,
    /// on_hold, ...) still count as live so the shopper is never enrolled a second time.
    /// </summary>
    public bool IsLive => !EndedStates.Contains(State);
}

/// <param name="Created">False when the shopper already held a live subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
