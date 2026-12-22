namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) offered by the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>The Maxio product id.</summary>
    public long Id { get; set; }

    /// <summary>The Maxio product handle — the stable identifier used to subscribe (e.g. "eshop-pro").</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>The recurring price, in whole currency units (e.g. 299.00).</summary>
    public decimal Price { get; set; }

    /// <summary>Numerical billing interval (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit: "day" or "month".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Trial price in whole currency units, when the plan has a trial.</summary>
    public decimal? TrialPrice { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public bool Taxable { get; set; }
}