namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered in the billing system's catalog.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }

    /// <summary>ISO currency code, or null when the billing system could not report it.</summary>
    public string? Currency { get; init; }

    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? SetupFeeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>True when the merchant requires a stored payment method before a customer can sign up.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
