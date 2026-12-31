using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's enrolment in a plan, as reported by the billing system of record.
/// </summary>
public record CustomerSubscription
{
    public long Id { get; init; }

    /// <summary>Null if the subscription is not tied to a catalog plan.</summary>
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>The recurring price this subscription is on, which may differ from the plan's current price.</summary>
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>The billing provider's state, e.g. "active", "trialing", "past_due" or "canceled".</summary>
    public required string State { get; init; }

    /// <summary>When the next charge is due, or null if the subscription will not be billed again.</summary>
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
