namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }
    public int BillingInterval { get; init; }
    public string? BillingIntervalUnit { get; init; }
    public decimal SetupFee { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>
    /// True when the plan can only be sold with a payment method on file, which this app does not collect.
    /// </summary>
    public bool RequiresPaymentMethod { get; init; }
}
