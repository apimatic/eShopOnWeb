using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription to a plan, as reported by the billing system of record.
/// </summary>
public record PlanSubscription
{
    public long Id { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>Recurring price this subscription is billed at, which may differ from the plan's current price.</summary>
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>Billing state, e.g. <c>active</c>, <c>past_due</c> or <c>canceled</c>.</summary>
    public required string State { get; init; }

    /// <summary>When the subscription is next billed, or null if it will not be billed again.</summary>
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>Amount invoiced but not yet paid.</summary>
    public decimal OutstandingBalance { get; init; }
}

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper was already subscribed and nothing new was created.</param>
public record SubscribeResult(PlanSubscription Subscription, bool Created);
