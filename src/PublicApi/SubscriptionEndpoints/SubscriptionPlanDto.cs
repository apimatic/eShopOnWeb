namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan available for purchase.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Stable plan handle used when subscribing (POST /api/subscriptions).</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public int PriceInCents { get; set; }

    /// <summary>Recurring price as a decimal amount (PriceInCents / 100).</summary>
    public decimal Price { get; set; }

    /// <summary>Billing interval magnitude, e.g. 1 for a monthly plan.</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit, e.g. "month".</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>Handle of the product family (catalog) that contains this plan.</summary>
    public string? ProductFamilyHandle { get; set; }
}