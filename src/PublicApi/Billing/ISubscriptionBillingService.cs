using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing for eShopOnWeb shoppers. Maxio Advanced Billing is the system of
/// record: nothing about customers or subscriptions is stored locally.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans offered in the configured product family.</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted);

    /// <summary>
    /// Ensures a billing customer exists for the shopper and subscribes them to <paramref name="planHandle"/>.
    /// Idempotent: a repeat while a live subscription to that plan exists returns it instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle);

    /// <summary>The shopper's subscriptions (empty when the shopper has never subscribed).</summary>
    Task<IReadOnlyList<SubscriptionDetails>> ListMySubscriptionsAsync(string userName, CancellationToken requestAborted);

    /// <summary>Moves one of the shopper's subscriptions to another plan, effective immediately.</summary>
    Task<SubscriptionDetails> SwitchPlanAsync(string userName, int subscriptionId, string planHandle);

    /// <summary>Cancels one of the shopper's subscriptions immediately.</summary>
    Task<SubscriptionDetails> CancelAsync(string userName, int subscriptionId);
}

/// <summary>A plan offered for subscription (a Maxio product in the configured family).</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plan list. <see cref="Truncated"/> is true when the list was cut short by the page cap.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A subscription as Maxio reports it.</summary>
public sealed record SubscriptionDetails(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>Outcome of a subscribe: <see cref="Created"/> is false when an existing subscription satisfied the request.</summary>
public sealed record SubscribeResult(SubscriptionDetails Subscription, bool Created);
