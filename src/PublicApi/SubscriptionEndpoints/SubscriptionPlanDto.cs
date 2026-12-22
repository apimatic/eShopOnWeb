namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan offered by the configured Maxio product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>
    /// Maxio product id. Numeric ids are not stable across Maxio re-seeds;
    /// prefer <see cref="Handle"/>.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Stable Maxio handle of the plan (e.g. "eshop-pro").
    /// </summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>
    /// Recurring price in cents (e.g. 29900 = $299.00).
    /// </summary>
    public int PriceInCents { get; set; }

    public int? Interval { get; set; }

    /// <summary>
    /// Billing interval unit (e.g. "month").
    /// </summary>
    public string? IntervalUnit { get; set; }

    public bool IsTaxable { get; set; }
}