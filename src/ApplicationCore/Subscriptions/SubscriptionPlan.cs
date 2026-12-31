namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A plan a shopper can subscribe to. <see cref="Handle"/> is the stable identifier; the billing
/// provider's numeric ids are not stable and are deliberately not exposed.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }

    /// <summary>Recurring price, charged every <see cref="Interval"/> <see cref="IntervalUnit"/>s.</summary>
    public decimal Price { get; init; }
    public required string Currency { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>One-off charge at signup, if any.</summary>
    public decimal? SetupFee { get; init; }

    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>True when the plan cannot be subscribed to without a stored payment method.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
