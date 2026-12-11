using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan offered for subscription (a product of the configured Maxio product family).</summary>
public sealed record SubscriptionPlan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans of the configured product family. <see cref="IsComplete"/> is <c>false</c> when the
/// page cap stopped the read before the provider signalled the end of the list.
/// </summary>
public sealed record PlanCatalog(string ProductFamilyHandle, IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>The shopper a subscription is for, derived from the authenticated caller.</summary>
public sealed record Subscriber(string UserName, string Email, string FirstName, string LastName);

/// <summary>A subscription as held by Maxio (the system of record).</summary>
public sealed record BilledSubscription(
    int Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);

/// <summary>Result of a subscribe call: the subscription, and whether this call created it.</summary>
public sealed record SubscribeOutcome(BilledSubscription Subscription, bool Created);
