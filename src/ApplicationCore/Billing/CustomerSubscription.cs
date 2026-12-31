using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record CustomerSubscription
{
    public required int Id { get; init; }
    public int? PlanId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string? State { get; init; }
    /// <summary>True once the subscription can no longer bill, so subscribing to the plan again is legitimate.</summary>
    public bool HasEnded { get; init; }
    /// <summary>Null when no further charge is scheduled.</summary>
    public DateTimeOffset? NextBillingAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
}
