using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan the shopper can subscribe to (a Maxio product in the configured product family).</summary>
public record BillingPlan(
    int? Id,
    string Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans on offer. <see cref="Truncated"/> is true when the page walk hit its cap, i.e. the list may be
/// incomplete.
/// </summary>
public record PlanCatalog(IReadOnlyList<BillingPlan> Plans, bool Truncated);

/// <summary>The Maxio customer that stands for an eShopOnWeb user.</summary>
public record BillingCustomer(int Id, string? Reference);

/// <summary>A Maxio subscription, as this application reports it.</summary>
public record BillingSubscription(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    string? PendingPlanHandle,
    int? CustomerId,
    string? CustomerReference);

/// <summary>The outcome of a write: the resulting subscription, and whether this call created it.</summary>
public record SubscriptionWriteResult(BillingSubscription Subscription, bool Created);
