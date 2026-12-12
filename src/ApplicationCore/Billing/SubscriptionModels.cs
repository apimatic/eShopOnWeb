using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A subscription plan offered to shoppers.</summary>
public sealed record SubscriptionPlan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit)
{
    public decimal Price => PriceInCents / 100m;
}

/// <summary>
/// The plan catalog. <see cref="Truncated"/> is true when the catalog read stopped at its page cap,
/// so the list may be missing plans.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as reported by the billing system of record.</summary>
public sealed record SubscriptionSummary(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    string? State,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    string? Reference)
{
    public decimal? Price => PriceInCents is null ? null : PriceInCents.Value / 100m;
}

public enum SubscribeOutcomeKind
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,

    /// <summary>The shopper already holds a live subscription to the requested plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>
    /// The create was sent, but its outcome could not be confirmed yet. It is settled automatically on the
    /// shopper's next subscribe or my-subscriptions call.
    /// </summary>
    PendingConfirmation,
}

public sealed record SubscribeOutcome(SubscribeOutcomeKind Kind, SubscriptionSummary? Subscription, string PlanHandle);

/// <summary>
/// A shopper's subscriptions. <see cref="PendingConfirmation"/> is true when a subscribe request is still
/// being confirmed with the billing provider, so the list may not show it yet.
/// </summary>
public sealed record MySubscriptions(IReadOnlyList<SubscriptionSummary> Subscriptions, bool PendingConfirmation);
