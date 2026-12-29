using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The eShopOnWeb user a subscription operation acts for (resolved from the JWT, never from a request body).</summary>
public sealed record SubscriptionUser(string Id, string Email);

/// <summary>A plan offered for subscription.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plan list; <see cref="IsComplete"/> is false when the walk stopped at its page cap.</summary>
public sealed record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>A subscription as shown to the shopper.</summary>
public sealed record SubscriptionInfo(
    int SubscriptionId,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);
