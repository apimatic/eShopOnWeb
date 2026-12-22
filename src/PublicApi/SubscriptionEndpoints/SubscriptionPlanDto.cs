namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A recurring plan available for subscription.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Stable handle for the plan; use this when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>The recurring price, in the smallest currency unit (cents).</summary>
    public int PriceInCents { get; set; }

    /// <summary>The recurring price, in whole currency units.</summary>
    public decimal Price { get; set; }

    /// <summary>Number of <see cref="IntervalUnit"/> between billings.</summary>
    public int? Interval { get; set; }

    /// <summary>Unit of <see cref="Interval"/>, e.g. "month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Whether a payment method is required before the plan can be enrolled.</summary>
    public bool RequiresCreditCard { get; set; }

    public bool Taxable { get; set; }
}