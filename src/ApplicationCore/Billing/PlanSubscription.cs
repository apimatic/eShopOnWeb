using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A shopper's subscription to a plan, as held by the billing provider.</summary>
public record PlanSubscription
{
    public required int Id { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }

    /// <summary>True when the subscription is over for good, so the shopper may subscribe to the plan again.</summary>
    public required bool HasEnded { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public bool CancelsAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
