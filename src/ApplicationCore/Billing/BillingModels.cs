using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A plan shoppers can subscribe to.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit);

/// <param name="IsTruncated">True when the provider had more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

public record BillingCustomer(int Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

/// <param name="IsEnded">True when the subscription is over and the plan may be subscribed to again.</param>
public record PlanSubscription(
    int Id,
    string? Reference,
    int? CustomerId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    bool IsEnded);

public enum SubscribeOutcome
{
    Created,
    AlreadySubscribed,
    /// <summary>The provider has not confirmed the result yet; asking again is safe.</summary>
    Pending
}

/// <param name="Subscription">Null only when <paramref name="Outcome"/> is <see cref="SubscribeOutcome.Pending"/>.</param>
public record SubscribeResult(SubscribeOutcome Outcome, PlanSubscription? Subscription);
