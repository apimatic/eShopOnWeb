using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A shopper's subscription as the billing system of record reports it.
/// </summary>
/// <param name="IsLive">
/// False only once the subscription has ended (canceled, expired, failed to create...).
/// A shopper with a live subscription cannot start another one.
/// </param>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    string? ProductFamilyHandle,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsLive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt);
