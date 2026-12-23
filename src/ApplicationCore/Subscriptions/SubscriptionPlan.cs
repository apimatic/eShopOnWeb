namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing system. <see cref="Handle"/> is the stable identifier;
/// the billing system's numeric ids are not stable and are deliberately not exposed.
/// </summary>
public record SubscriptionPlan(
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
    /// True when the plan can only be started with a stored payment method, which this application does not capture.
    /// </summary>
    public bool RequiresPaymentMethod { get; init; }
}
