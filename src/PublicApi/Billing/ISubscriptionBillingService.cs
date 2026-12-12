using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, with Maxio Advanced Billing as the system of record.
/// Nothing is stored locally: every answer is read from (or settled against) Maxio.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans offered: the non-archived products of the configured product family.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted);

    /// <summary>
    /// Subscribes the user to the plan. Idempotent per (user, plan): a repeat, a race or a retry after a
    /// dropped call returns the same subscription with <see cref="SubscribeResult.Created"/> = false.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken requestAborted);

    /// <summary>All subscriptions the user's Maxio customer holds (empty when the user never subscribed).</summary>
    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(string userName, CancellationToken requestAborted);
}

/// <summary>The eShopOnWeb user being billed. <see cref="UserName"/> is the identity from the JWT.</summary>
public sealed record BillingUser(string UserName, string Email);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    int? ProductId);

/// <param name="Plans">The plans found.</param>
/// <param name="IsComplete">False when the listing stopped at the page cap — more plans may exist.</param>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public sealed record SubscriptionSummary(
    int Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);

/// <param name="Subscription">The subscription as Maxio holds it.</param>
/// <param name="Created">True when this request created it; false when an existing one was returned.</param>
public sealed record SubscribeResult(SubscriptionSummary Subscription, bool Created);
