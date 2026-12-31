using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's enrollment in a plan, as reported by the billing system of record.
/// </summary>
public record Subscription
{
    public long Id { get; init; }

    /// <summary>The unique key this application assigned when it created the subscription.</summary>
    public string? Reference { get; init; }

    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>The recurring price of this subscription, which can differ from the plan's current price.</summary>
    public decimal Price { get; init; }

    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>Null once the subscription has ended, because it will not be billed again.</summary>
    public DateTimeOffset? NextBillingDate { get; init; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// True when the subscription is over for good. Paused or delinquent subscriptions have not ended:
    /// they can resume billing, so subscribing again would bill the shopper twice.
    /// </summary>
    public bool HasEnded { get; init; }
}
