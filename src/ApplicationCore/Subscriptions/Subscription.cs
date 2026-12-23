using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's enrolment in a <see cref="SubscriptionPlan"/>, as recorded by the billing system of record.
/// </summary>
public sealed record Subscription
{
    public required long Id { get; init; }

    /// <summary>Raw lifecycle state reported by the billing system (see <see cref="SubscriptionStates"/>).</summary>
    public required string State { get; init; }

    public long? PlanId { get; init; }

    public string? PlanHandle { get; init; }

    public string? PlanName { get; init; }

    /// <summary>Recurring amount this subscription is billed, in the minor unit of <see cref="Currency"/>.</summary>
    public long? PriceInCents { get; init; }

    public string? Currency { get; init; }

    public int? Interval { get; init; }

    public string? IntervalUnit { get; init; }

    /// <summary>When the next charge will be attempted; <c>null</c> once the subscription has ended.</summary>
    public DateTimeOffset? NextBillingAt { get; init; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    public DateTimeOffset? ActivatedAt { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? CanceledAt { get; init; }

    /// <summary>How the billing system collects payment (for example <c>remittance</c> = invoiced).</summary>
    public string? PaymentCollectionMethod { get; init; }

    /// <summary>Outstanding balance, in the minor unit of <see cref="Currency"/>.</summary>
    public long? BalanceInCents { get; init; }

    /// <summary><c>true</c> while the subscription has not reached a terminal state.</summary>
    public bool IsOngoing => !SubscriptionStates.IsEnded(State);
}
