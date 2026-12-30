using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb user a billing call is made for, resolved from the caller's token.</summary>
/// <param name="CustomerReference">Stable, unique key of the billing customer for this user.</param>
public sealed record Subscriber(string CustomerReference, string Email, string FirstName, string LastName);

/// <summary>A plan (product) offered for subscription.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plan catalog. <see cref="Truncated"/> is true when the provider had more plans than were read.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A subscription as held by the billing system of record.</summary>
public sealed record BillingSubscription(
    int Id,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    string? PendingPlanHandle);

/// <summary>A caller's subscriptions. <see cref="Truncated"/> is true when not every subscription could be read.</summary>
public sealed record SubscriptionList(IReadOnlyList<BillingSubscription> Subscriptions, bool Truncated);
