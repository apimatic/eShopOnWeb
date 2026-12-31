namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. Plans are identified by <see cref="Handle"/>;
/// the billing provider's numeric ids are not stable and are deliberately not exposed.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }

    /// <summary>ISO currency code, or null when the billing provider could not report it.</summary>
    public string? Currency { get; init; }

    /// <summary>Billing period length, in <see cref="IntervalUnit"/>s ("month" or "day").</summary>
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }

    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>True when the plan cannot be subscribed to without a stored payment method.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
