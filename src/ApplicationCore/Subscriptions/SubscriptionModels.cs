using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A recurring plan offered by the billing system (one product in the configured product family).</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans on offer. <see cref="Truncated"/> is true when the read stopped at its page cap while more
/// plans may exist, so callers never mistake a partial catalog for the whole one.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A subscription as the billing system of record reports it.</summary>
public sealed record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string State,
    string? PaymentCollectionMethod,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);

/// <summary>The caller's subscriptions; <see cref="Truncated"/> is true when the read stopped at its page cap.</summary>
public sealed record CustomerSubscriptionList(IReadOnlyList<CustomerSubscription> Subscriptions, bool Truncated);

/// <summary>Outcome of a subscribe request. <see cref="Created"/> is false when an existing subscription was returned.</summary>
public sealed record SubscribeResult(CustomerSubscription Subscription, bool Created);

/// <summary>The eShopOnWeb shopper being enrolled. <see cref="UserName"/> is the stable identity from the token.</summary>
public sealed record SubscriberProfile(string UserName, string Email, string? FirstName, string? LastName);
