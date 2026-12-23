namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A plan a shopper can subscribe to. Amounts are in major currency units (e.g. dollars).
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }

    /// <summary>ISO currency code, or null when the billing system could not report it.</summary>
    public string? Currency { get; init; }

    /// <summary>The plan renews every <see cref="Interval"/> <see cref="IntervalUnit"/>s, e.g. 1 month.</summary>
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }

    public decimal SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>True when the plan cannot be started without a stored payment method.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
