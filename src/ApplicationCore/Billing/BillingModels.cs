using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A recurring plan the shop offers. <see cref="Handle"/> is its stable key; provider ids are not exposed.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// The plans on offer. <see cref="IsTruncated"/> is true when the catalog was larger than the read cap,
/// in which case <see cref="Plans"/> is not the whole list.
/// </summary>
public sealed record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>The shopper as the billing flow needs them. <see cref="BuyerId"/> is the eShop user name.</summary>
public sealed record BillingBuyer(string BuyerId, string Email, string FirstName, string LastName);

public sealed record BillingCustomer(long Id, string Reference);

public sealed record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public sealed record NewBillingSubscription(long CustomerId, string ProductHandle, string Reference);

public sealed record BillingSubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);

public enum SubscribeOutcome
{
    /// <summary>This request created the subscription.</summary>
    Created,
    /// <summary>The buyer already had a subscription to this plan; it is returned unchanged.</summary>
    AlreadySubscribed,
    /// <summary>
    /// The request is still being processed, or an earlier attempt's outcome is not yet known.
    /// Repeating the same request later returns the final result; it never creates a duplicate.
    /// </summary>
    Pending
}

public sealed record SubscribeResult(SubscribeOutcome Outcome, BillingSubscription? Subscription)
{
    public static SubscribeResult Pending { get; } = new(SubscribeOutcome.Pending, null);
}
