namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan shoppers can subscribe to. Amounts are in major currency units.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequiresPaymentMethod { get; init; }
}
