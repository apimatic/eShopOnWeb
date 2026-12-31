using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A shopper's subscription as the billing provider currently reports it.</summary>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool HasEnded,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt);

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper was already subscribed and nothing was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
