namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscribable plan, backed by a Maxio product within the configured product family.
/// </summary>
public class MaxioSubscriptionPlan
{
    public long Id { get; set; }

    /// <summary>Stable API handle of the product (e.g. "eshop-pro").</summary>
    public string? Handle { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    /// <summary>Numerical billing interval, e.g. 1.</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit: "month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    /// <summary>Whether a payment profile is required at signup for this plan.</summary>
    public bool RequiresCreditCard { get; set; }

    public bool IsTaxable { get; set; }
}