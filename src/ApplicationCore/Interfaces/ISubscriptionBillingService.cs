using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, with the billing provider as system of record. Parallel to (and
/// independent from) the one-time Basket/Order checkout.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans currently offered (the configured product family's non-archived products).</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="subscriber"/> and enrolls them in
    /// <paramref name="planHandle"/>. Idempotent per subscriber and plan.
    /// </summary>
    Task<SubscriptionEnrollment> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);

    /// <summary>The subscriber's subscriptions as the billing provider holds them.</summary>
    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken);
}

/// <param name="UserName">The authenticated user name (stable identity).</param>
/// <param name="Email">The user's e-mail address.</param>
public sealed record Subscriber(string UserName, string Email);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Truncated">True when the provider had more plans than were read; the list is partial.</param>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public sealed record SubscriptionSummary(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);

/// <param name="Created">False when an existing subscription for the same plan was returned (idempotent replay).</param>
public sealed record SubscriptionEnrollment(SubscriptionSummary Subscription, bool Created);
