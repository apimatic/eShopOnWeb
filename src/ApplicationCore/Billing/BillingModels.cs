using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb shopper as the billing system knows them. <see cref="Reference"/> is the stable,
/// deterministic key that ties the shopper to exactly one billing-system customer.
/// </summary>
public sealed record BillingCustomer(string Reference, string Email, string FirstName, string LastName);

/// <summary>A subscription plan offered to shoppers (one product of the configured product family).</summary>
public sealed record SubscriptionPlan(
    int Id,
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plans currently on offer. <see cref="IsTruncated"/> is true when the list was cut short.</summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>One of a shopper's subscriptions, as held by the billing system of record.</summary>
public sealed record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);

/// <summary>A shopper's subscriptions. <see cref="IsTruncated"/> is true when the list was cut short.</summary>
public sealed record CustomerSubscriptionList(IReadOnlyList<CustomerSubscription> Subscriptions, bool IsTruncated);

/// <summary>
/// Outcome of a subscribe request. <see cref="Created"/> is false when the shopper already held a live
/// subscription to the plan (a repeated or concurrent request) and that subscription is returned instead.
/// </summary>
public sealed record SubscribeResult(CustomerSubscription Subscription, bool Created);
