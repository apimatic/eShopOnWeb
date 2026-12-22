using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A customer's enrollment in a subscription plan, as held by the billing system
/// of record (Maxio Advanced Billing).
/// </summary>
public record Subscription(
    long Id,
    string? Reference,
    /// <summary>Maxio subscription state, e.g. <c>active</c>, <c>trialing</c>, <c>past_due</c>, <c>canceled</c>.</summary>
    string State,
    string? PlanHandle,
    string? PlanName,
    int PriceInCents,
    int Interval,
    string? IntervalUnit,
    DateTime? ActivatedAt,
    DateTime? CurrentPeriodStartedAt,
    /// <summary>
    /// When the next regularly scheduled billing attempt will occur. Mapped from the
    /// Maxio <c>current_period_ends_at</c> field, which the Maxio API defines as the
    /// end of the current recurring period, i.e. the next charge.
    /// </summary>
    DateTime? NextBillingAt,
    DateTime? CreatedAt,
    DateTime? ExpiresAt,
    DateTime? CanceledAt);