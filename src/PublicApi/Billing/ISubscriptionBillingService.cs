using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing for a shopper. The billing system of record (Maxio Advanced Billing)
/// owns every subscription; nothing is persisted locally.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans this shop offers (the configured product family).</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to <paramref name="planHandle"/>. Idempotent: if the shopper already holds a live
    /// subscription to that plan it is returned (<see cref="SubscribeResult.Created"/> is false).
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken);

    /// <summary>The shopper's subscriptions (empty when they have never subscribed).</summary>
    Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>Moves one of the shopper's subscriptions to another plan. A no-op when it is already on that plan.</summary>
    Task<SubscriptionInfo> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken);

    /// <summary>Cancels one of the shopper's subscriptions immediately. A no-op when it is already canceled.</summary>
    Task<SubscriptionInfo> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken);
}

/// <summary>The authenticated shopper, as known to eShopOnWeb.</summary>
/// <param name="UserName">The identity user name (from the JWT).</param>
/// <param name="Email">The shopper's e-mail address.</param>
public sealed record BillingCustomer(string UserName, string Email);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal? Price,
    int? Interval,
    string? IntervalUnit);

/// <param name="Plans">The plans offered.</param>
/// <param name="IsTruncated">True when the catalog read stopped at its page cap, so <paramref name="Plans"/> may be incomplete.</param>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

public sealed record SubscriptionInfo(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when an existing live subscription was returned (a repeat request).</param>
public sealed record SubscribeResult(SubscriptionInfo Subscription, bool Created);
