namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to, as currently defined in the billing system.
/// </summary>
public record SubscriptionPlan
{
    /// <summary>Stable identifier of the plan. Numeric ids are not exposed because the billing system may reassign them.</summary>
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? SetupFeeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>True when the plan can only be sold with a payment method on file.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
