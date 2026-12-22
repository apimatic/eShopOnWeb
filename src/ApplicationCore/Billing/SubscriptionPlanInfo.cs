namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription plan (recurring offering) available for purchase, as modeled by the billing system.
/// </summary>
public class SubscriptionPlanInfo
{
    /// <summary>Unique identifier of the plan in the billing system.</summary>
    public long Id { get; set; }

    /// <summary>Stable, human-readable handle for the plan.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>Display name of the plan.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Description of the plan, if any.</summary>
    public string? Description { get; set; }

    /// <summary>Recurring price of the plan, in major currency units (e.g. 299.00).</summary>
    public decimal Price { get; set; }

    /// <summary>ISO 4217 currency code of the price, when the billing system exposes it
    /// (Maxio treats currency as a site-level property, so plan listings may not carry it).</summary>
    public string? CurrencyCode { get; set; }

    /// <summary>Billing interval unit (e.g. "months", "weeks").</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>Number of interval units between billings (e.g. 1 for monthly).</summary>
    public int IntervalCount { get; set; }

    /// <summary>Length of the free trial in days; 0 or null when the plan has no trial.</summary>
    public int? TrialPeriodDays { get; set; }

    /// <summary>Handle of the product family that contains this plan.</summary>
    public string? ProductFamilyHandle { get; set; }
}