namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered by the billing provider. Amounts are in the major currency unit.
/// </summary>
public record BillingPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string Currency,
    int Interval,
    string IntervalUnit)
{
    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>
    /// The plan can only be sold with a stored payment method, which this application does not capture.
    /// </summary>
    public bool RequiresPaymentMethod { get; init; }
}
