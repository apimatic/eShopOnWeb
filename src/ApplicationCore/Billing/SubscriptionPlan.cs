namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan shoppers can subscribe to.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }

    /// <summary>ISO currency code, or null when the billing system could not tell us.</summary>
    public string? Currency { get; init; }

    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public decimal? SetupFee { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>
    /// True when the plan can only be bought with a payment method on file.
    /// </summary>
    public bool RequiresPaymentMethod { get; init; }
}
