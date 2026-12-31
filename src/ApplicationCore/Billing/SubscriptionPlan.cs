namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
public record SubscriptionPlan
{
    /// <summary>Stable identifier of the plan. Numeric ids are deliberately not exposed: the billing system may reassign them.</summary>
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal Price { get; init; }
    /// <summary>ISO currency code, or null when the billing system could not report it.</summary>
    public string? Currency { get; init; }
    /// <summary>Number of <see cref="IntervalUnit"/>s between renewals.</summary>
    public int Interval { get; init; }
    /// <summary>"month" or "day".</summary>
    public string? IntervalUnit { get; init; }
    public decimal? SetupFee { get; init; }
    public decimal? TrialPrice { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    /// <summary>The plan can only be subscribed to with a payment method on file.</summary>
    public bool RequiresPaymentMethod { get; init; }
}
