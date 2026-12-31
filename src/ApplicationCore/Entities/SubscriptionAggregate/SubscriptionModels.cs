using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>A recurring plan offered to shoppers, as defined in the billing system.</summary>
public record SubscriptionPlan(
    string Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequiresPaymentMethod)
{
    public decimal? Price => PriceInCents / 100m;
}

/// <param name="Plans">The plans that can be subscribed to.</param>
/// <param name="Truncated">True when the billing system holds more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription, as held by the billing system.</summary>
/// <param name="HasEnded">The subscription no longer bills and does not block subscribing again.</param>
public record CustomerSubscription(
    int? Id,
    int? CustomerId,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    bool HasEnded,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod)
{
    public decimal? Price => PriceInCents / 100m;
}

public record BillingCustomer(int Id, string? Reference);

/// <param name="Subscription">The subscription the shopper now holds for the requested plan.</param>
/// <param name="Created">False when the shopper already held it and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

/// <summary>The signed-in shopper, taken from the authenticated identity.</summary>
public record Subscriber(string UserName, string Email)
{
    /// <summary>
    /// The key that links an eShop user to a billing customer. Derived from the user name rather than
    /// the identity user id so the link survives the identity store being recreated.
    /// </summary>
    public string CustomerReference => $"eshop:{UserName.Trim().ToLowerInvariant()}";
}
