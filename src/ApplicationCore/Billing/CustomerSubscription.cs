using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription, as reported by the billing system of record.
/// </summary>
public record CustomerSubscription
{
    public long Id { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>
    /// The recurring price this subscription is locked in at, which can differ from the plan's current price.
    /// </summary>
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }

    /// <summary>
    /// When the next charge is due, or null when no further charge will be made.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
