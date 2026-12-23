namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to. Identified by its handle: the billing system's
/// numeric ids are not stable, so they are never exposed or stored.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }

    /// <summary>ISO currency code, or null when the billing system could not report it.</summary>
    public string? Currency { get; init; }

    public int Interval { get; init; }

    /// <summary>"month" or "day".</summary>
    public string? IntervalUnit { get; init; }

    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequiresPaymentMethod { get; init; }
}
