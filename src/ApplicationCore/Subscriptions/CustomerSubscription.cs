using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as reported by the billing provider.
/// </summary>
public sealed record CustomerSubscription
{
    public long Id { get; init; }

    /// <summary>Provider lifecycle state, e.g. <c>active</c>, <c>past_due</c>, <c>canceled</c>.</summary>
    public required string State { get; init; }

    /// <summary>The reference eShopOnWeb assigned to the subscription when it created it.</summary>
    public string? Reference { get; init; }

    /// <summary>Provider id of the customer that owns the subscription.</summary>
    public long? CustomerId { get; init; }

    /// <summary>Null when the provider reports a subscription that is not tied to a plan.</summary>
    public string? PlanHandle { get; init; }

    public string? PlanName { get; init; }

    /// <summary>The recurring amount this subscription is billed, in the smallest currency unit.</summary>
    public long? PriceInCents { get; init; }

    public string? Currency { get; init; }

    public int? Interval { get; init; }

    public string? IntervalUnit { get; init; }

    /// <summary>When the provider will next bill the subscription.</summary>
    public DateTimeOffset? NextBillingAt { get; init; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    public DateTimeOffset? ActivatedAt { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? CanceledAt { get; init; }

    /// <summary>How the provider collects payment, e.g. <c>remittance</c> (invoice) or <c>automatic</c>.</summary>
    public string? PaymentCollectionMethod { get; init; }

    /// <summary>True once the subscription can never bill again; see <see cref="SubscriptionStates"/>.</summary>
    public bool HasEnded => SubscriptionStates.HasEnded(State);
}
