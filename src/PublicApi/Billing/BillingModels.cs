using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb shopper as Maxio knows them. <see cref="Reference"/> is the stable key of the Maxio customer.</summary>
public sealed record BillingCustomerIdentity(string Reference, string Email, string FirstName, string LastName);

public sealed record SubscriptionPlan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>The plans offered. <see cref="Truncated"/> is true when the catalog was larger than the page cap.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public sealed record BillingSubscription(
    int Id,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt,
    string? PaymentCollectionMethod);

/// <summary>The caller's subscriptions. <see cref="MayBeIncomplete"/> is true when the provider's list may have been capped.</summary>
public sealed record SubscriptionList(IReadOnlyList<BillingSubscription> Subscriptions, bool MayBeIncomplete);

/// <param name="Created">false when the caller already held a live subscription to the plan (an idempotent repeat).</param>
public sealed record SubscribeOutcome(BillingSubscription Subscription, bool Created);
