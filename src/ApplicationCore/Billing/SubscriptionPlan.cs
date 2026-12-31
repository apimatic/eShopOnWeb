namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered by the billing system of record. Plans are identified by
/// <see cref="Handle"/>; the provider's numeric ids are not stable and are never exposed.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }

    /// <summary>ISO currency code, or null when the billing system could not report it.</summary>
    public string? Currency { get; init; }

    /// <summary>The plan renews every <see cref="BillingInterval"/> <see cref="BillingIntervalUnit"/>s.</summary>
    public int BillingInterval { get; init; }
    public string? BillingIntervalUnit { get; init; }
    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>True when the merchant only accepts signups that have a payment method on file.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
