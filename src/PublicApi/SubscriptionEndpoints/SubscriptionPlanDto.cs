namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) from the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Stable plan handle — pass this as <c>planHandle</c> when subscribing.</summary>
    public string? Handle { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>Recurring price in the plan's currency minor units (e.g. cents).</summary>
    public int PriceInCents { get; set; }

    /// <summary>Recurring price as a decimal (e.g. 299.00).</summary>
    public decimal Price { get; set; }

    /// <summary>Billing interval count (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit (e.g. "month").</summary>
    public string? IntervalUnit { get; set; }

    public bool Taxable { get; set; }
}