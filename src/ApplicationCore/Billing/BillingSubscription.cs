using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription as reported by the billing system of record.
/// </summary>
/// <param name="State">Provider lifecycle state, see <see cref="SubscriptionStates"/>.</param>
/// <param name="Reference">Our own unique key for the subscription, when it was created by this application.</param>
/// <param name="PriceInCents">The recurring amount actually subscribed to (may differ from the plan's current list price).</param>
/// <param name="NextBillingAt">When the next charge / invoice will be raised.</param>
public sealed record BillingSubscription(
    long Id,
    string State,
    string? Reference,
    long? CustomerId,
    long? PlanId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt);

/// <summary>
/// Data needed to enroll an existing billing customer in a plan.
/// </summary>
/// <param name="Reference">Our own unique key for the subscription; the billing system guarantees one subscription per reference.</param>
public sealed record NewBillingSubscription(long CustomerId, string PlanHandle, string Reference);
