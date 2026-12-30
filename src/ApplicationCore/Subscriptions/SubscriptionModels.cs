using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb shopper a billing operation acts for. <see cref="UserName"/> is the stable identity
/// (the authenticated principal's name); <see cref="Email"/> is used only when a billing customer must be created.
/// </summary>
public sealed record ShopperIdentity(string UserName, string? Email);

/// <summary>A recurring plan a shopper can subscribe to.</summary>
public sealed record SubscriptionPlan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod)
{
    public decimal Price => PriceInCents / 100m;
}

/// <summary>
/// The plans on offer. <see cref="Truncated"/> is true when the catalog was larger than the integration reads,
/// in which case <see cref="Plans"/> is incomplete.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as held by the billing system of record.</summary>
public sealed record SubscriptionDetails(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt)
{
    public decimal? Price => PriceInCents is { } cents ? cents / 100m : null;
}

/// <summary>Outcome of a subscribe call. <see cref="Created"/> is false when an existing subscription satisfied it.</summary>
public sealed record SubscribeResult(SubscriptionDetails Subscription, bool Created);
