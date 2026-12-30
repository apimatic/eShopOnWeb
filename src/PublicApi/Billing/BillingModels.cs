using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan the shopper can subscribe to (a Maxio product in the configured product family).</summary>
public record SubscriptionPlan(
    string Handle,
    string? Name,
    string? Description,
    decimal? Price,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plan catalogue. <see cref="IsTruncated"/> is true when the page cap cut the list short.</summary>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>A shopper's subscription as reported by Maxio (the system of record).</summary>
public record SubscriptionSummary(
    int Id,
    string? State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod);

/// <summary>Result of a subscribe call. <see cref="Created"/> is false when an existing subscription answered a repeat.</summary>
public record SubscribeResult(SubscriptionSummary Subscription, bool Created);
