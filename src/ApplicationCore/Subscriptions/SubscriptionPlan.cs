namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. Identified by its handle: the billing provider's
/// numeric ids are not stable across catalog re-seeds.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }
    public required string Currency { get; init; }
    public int BillingInterval { get; init; }
    public required string BillingIntervalUnit { get; init; }
    public decimal SetupFee { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>The plan can only be taken out with a stored payment method, which this app does not capture.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
