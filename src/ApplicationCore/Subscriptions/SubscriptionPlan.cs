namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. The billing provider owns the catalog; nothing here is persisted locally.
/// </summary>
public record SubscriptionPlan
{
    /// <summary>Stable identifier of the plan. Provider ids are not stable and are deliberately not exposed.</summary>
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }

    /// <summary>ISO currency code, or null when the provider could not tell us.</summary>
    public string? Currency { get; init; }

    /// <summary>The plan renews every <see cref="Interval"/> <see cref="IntervalUnit"/>s, e.g. every 1 month.</summary>
    public int Interval { get; init; }
    public required string IntervalUnit { get; init; }

    /// <summary>One-off charge at signup, if the plan has one.</summary>
    public decimal? SetupFee { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public decimal? TrialPrice { get; init; }

    /// <summary>True when the plan cannot be taken out without a payment method on file.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
