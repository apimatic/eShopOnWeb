namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to, as currently published by the billing system.
/// </summary>
public record SubscriptionPlan
{
    /// <summary>Stable, site-independent identifier. Numeric ids are deliberately not exposed: they change on re-seed.</summary>
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }

    /// <summary>The plan renews every <see cref="Interval"/> <see cref="IntervalUnit"/>s, e.g. 1 month.</summary>
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }

    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    public bool RequiresPaymentMethod { get; init; }
}
