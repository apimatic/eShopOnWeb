namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. Amounts are in major currency units.
/// </summary>
public record SubscriptionPlan
{
    /// <summary>Stable identifier of the plan; this is what a shopper subscribes with.</summary>
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }

    /// <summary>The plan renews every <see cref="Interval"/> <see cref="IntervalUnit"/>s, e.g. 1 month.</summary>
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }

    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequiresPaymentMethod { get; init; }
}
