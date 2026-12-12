using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The shopper being billed. <see cref="UserName"/> is the stable identity the billing key derives from.</summary>
public sealed record Subscriber(string UserName, string Email);

/// <summary>A recurring plan offered by the shop.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The offered plans. <see cref="Truncated"/> is true when the catalog was larger than the
/// read limit, so <see cref="Plans"/> is not the complete set.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A subscription as recorded by the billing provider.</summary>
public sealed record SubscriptionDetails(
    int? Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);

/// <summary>
/// Outcome of a subscribe request. <see cref="Created"/> is false when the subscription already
/// existed (a repeat of an earlier request) — both are success.
/// </summary>
public sealed record SubscribeResult(SubscriptionDetails Subscription, bool Created);

/// <summary>
/// A subscriber's subscriptions. <see cref="PossiblyTruncated"/> is true when the provider may have
/// returned only its first page, so more subscriptions can exist than are listed.
/// </summary>
public sealed record SubscriptionList(IReadOnlyList<SubscriptionDetails> Subscriptions, bool PossiblyTruncated);
