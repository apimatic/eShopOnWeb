using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A user's enrollment in a plan, as reported by the billing system.
/// </summary>
public record CustomerSubscription
{
    public long Id { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>The recurring price this subscription pays, which may differ from the plan's current list price.</summary>
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>State as reported by the billing system, e.g. active, trialing, past_due, canceled.</summary>
    public required string State { get; init; }

    /// <summary>When the next charge is due (UTC), or null when no further charge is scheduled.</summary>
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
