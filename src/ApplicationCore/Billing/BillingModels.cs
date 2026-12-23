using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A plan shoppers can subscribe to.</summary>
/// <param name="Handle">Stable identifier of the plan; provider ids are not stable and are never exposed.</param>
/// <param name="Interval">Number of <paramref name="IntervalUnit"/>s between charges, e.g. 1 month.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <param name="IsTruncated">True when the catalog was larger than we were willing to read, so a missing plan is not proof of absence.</param>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>A customer record at the billing provider.</summary>
public record BillingCustomer(int Id, string Reference);

/// <summary>A subscription as the billing provider, our system of record, reports it.</summary>
/// <param name="IsLive">False once the subscription has ended for good. States we do not recognise count as live, so we never double-bill.</param>
/// <param name="NextBillingDate">Null when no further charge is scheduled.</param>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsLive,
    DateTimeOffset? NextBillingDate,
    bool CancelAtEndOfPeriod);

public enum SubscribeStatus
{
    /// <summary>A new subscription was created.</summary>
    Created,
    /// <summary>The shopper already held this plan; nothing new was created.</summary>
    AlreadySubscribed,
    /// <summary>A request is in flight, or its outcome is not known yet. It is settled in the background.</summary>
    Pending
}

/// <param name="Subscription">Set unless <paramref name="Status"/> is <see cref="SubscribeStatus.Pending"/>.</param>
public record SubscribeResult(SubscribeStatus Status, SubscriptionPlan Plan, CustomerSubscription? Subscription);
