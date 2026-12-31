using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A recurring plan offered by the billing provider.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Truncated">True when the provider had more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as the billing provider reports it.</summary>
/// <param name="IsEnded">True when the subscription is over and the plan can be subscribed to again.</param>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    bool IsEnded,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt);

public record BillingCustomer(int Id, string Reference);

public record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

/// <summary>The eShopOnWeb user a billing operation is performed for.</summary>
public record Shopper(string UserName, string? Email)
{
    /// <summary>
    /// Key that ties the eShopOnWeb user to their billing customer. The user name is used because
    /// identity ids are regenerated whenever the in-memory database restarts.
    /// </summary>
    public string CustomerReference => UserName.ToLowerInvariant();
}

/// <param name="Created">False when the shopper already held this subscription.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

/// <summary>Time limits applied around billing calls.</summary>
public record SubscriptionTimings
{
    /// <summary>Total time one incoming request may spend on billing.</summary>
    public TimeSpan RequestBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time allowed to re-read the provider after a write with an unknown outcome.</summary>
    public TimeSpan SettlementBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Age after which an unfinished claim is considered abandoned.</summary>
    public TimeSpan StaleClaimAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a duplicate request waits for the first one to finish.</summary>
    public TimeSpan InFlightWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan InFlightPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}
