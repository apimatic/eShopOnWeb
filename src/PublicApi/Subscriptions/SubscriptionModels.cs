using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The authenticated shopper, resolved from the JWT claims and the Identity store.
/// </summary>
public sealed record SubscriptionShopper(string UserId, string Email, string DisplayName);

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    long? PricePointId,
    string? PricePointHandle);

public sealed record SubscriptionDto(
    long Id,
    string State,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? NextBillingAt,
    string? ActivatedAt,
    long CustomerId,
    string? Reference,
    string? PaymentCollectionMethod);

public sealed record SubscribeResult(SubscriptionDto Subscription, bool Created);
