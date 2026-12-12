using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan offered for subscription: a product in the configured Maxio product family.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>One page of the product listing: the offered plans and how many products Maxio returned.</summary>
public sealed record PlanPage(IReadOnlyList<SubscriptionPlan> Plans, int ReturnedCount);

/// <summary>The plan catalog. <see cref="Truncated"/> is true when the page cap was reached before the end of the list.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A customer record at Maxio.</summary>
public sealed record BillingCustomerRecord(int Id, string? Reference);

/// <summary>A subscription as Maxio reports it.</summary>
public sealed record BillingSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    string? State,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt);

/// <summary>The eShopOnWeb user a billing operation is performed for (identity comes from the JWT).</summary>
public sealed record BillingUser(string UserName, string Email);

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created.</summary>
    Created,

    /// <summary>The caller already had this subscription; it is returned instead of creating a second one.</summary>
    Existing,

    /// <summary>Maxio's answer was lost; the subscription will be confirmed by GET /api/my-subscriptions.</summary>
    Pending,
}

public sealed record SubscribeResult(SubscribeOutcome Outcome, BillingSubscription? Subscription, string SubscriptionReference);

public sealed record MySubscriptionsResult(IReadOnlyList<BillingSubscription> Subscriptions, int PendingConfirmations);
