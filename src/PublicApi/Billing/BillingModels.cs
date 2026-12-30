using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb user as the billing system sees them.</summary>
/// <param name="CustomerReference">Stable, unique key of the user at Maxio (<c>customer.reference</c>). Never changes for a user.</param>
public sealed record BillingAccount(string CustomerReference, string UserName, string Email);

/// <summary>A plan the shopper can subscribe to (a Maxio product in the configured product family).</summary>
public sealed record SubscriptionPlan(
    int? ProductId,
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The offered plans; <see cref="Truncated"/> is true when the catalog was cut at the page cap.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as held by Maxio.</summary>
public sealed record CustomerSubscription(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    string State,
    bool IsActive,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    string? PendingPlanHandle);

/// <summary>The shopper's subscriptions; <see cref="Truncated"/> is true when the list was cut at the page cap.</summary>
public sealed record SubscriptionList(IReadOnlyList<CustomerSubscription> Subscriptions, bool Truncated);

/// <summary>Result of a subscribe: the subscription, and whether this request created it.</summary>
public sealed record SubscribeResult(CustomerSubscription Subscription, bool Created);
