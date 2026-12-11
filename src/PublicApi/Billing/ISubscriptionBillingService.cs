using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Recurring-subscription billing, parallel to (and independent of) the one-time basket/order flow.</summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans offered: the non-archived products of the configured product family.</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="shopper"/> and that they hold a subscription to
    /// <paramref name="planHandle"/>. Idempotent: a repeat, a race or a retry after a dropped call returns the
    /// same subscription and never creates a second customer or subscription.
    /// </summary>
    Task<ShopperSubscription> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken);

    /// <summary>The shopper's subscriptions; empty when they have never subscribed. Never creates a customer.</summary>
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string shopperReference, CancellationToken cancellationToken);
}

/// <summary>The store's view of the shopper, as the billing customer is created from it.</summary>
/// <param name="Reference">Stable identity of the eShopOnWeb user; the billing customer's reference.</param>
public sealed record BillingShopper(string Reference, string Email, string FirstName, string LastName);

public sealed record SubscriptionPlan(
    int? ProductId,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <param name="IsComplete">False when the catalog walk stopped at its page cap: more plans may exist.</param>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public sealed record ShopperSubscription(
    int? SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);
