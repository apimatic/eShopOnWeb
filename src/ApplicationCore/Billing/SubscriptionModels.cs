using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb shopper a billing operation is performed for. <see cref="UserName"/> is the stable
/// identity (the authenticated user name); <see cref="Email"/> is used when the billing customer is first created.
/// </summary>
public sealed record Subscriber(string UserName, string Email);

/// <summary>A plan a shopper can subscribe to, as offered by the billing system's catalog.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans on offer. <see cref="Truncated"/> is true when the catalog was larger than the integration
/// reads in one go, so <see cref="Plans"/> is not the complete list.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>One of a shopper's subscriptions, as held by the billing system of record.</summary>
public sealed record CustomerSubscription(
    int Id,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);
