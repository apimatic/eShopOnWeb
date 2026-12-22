namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscribable plan, as modeled by a Maxio "product" inside the configured product family.
/// </summary>
public class MaxioPlan
{
    /// <summary>Maxio product id (numeric ids are not stable across Maxio re-seeds; handles are).</summary>
    public long Id { get; set; }

    /// <summary>Stable plan handle, e.g. "eshop-pro".</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Site currency code, e.g. "USD" (sourced from the Maxio site).</summary>
    public string? Currency { get; set; }

    /// <summary>Billing interval count, e.g. 1.</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit, e.g. "month".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Whether Maxio is configured to require a credit card for this plan.</summary>
    public bool RequireCreditCard { get; set; }
}