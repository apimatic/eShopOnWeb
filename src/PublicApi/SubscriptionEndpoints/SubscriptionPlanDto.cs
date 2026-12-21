namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (Maxio product) offered by the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>The Maxio product handle — the value to subscribe to.</summary>
    public string? Handle { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>Product price in cents (e.g. 29900 = $299.00).</summary>
    public long? PriceInCents { get; set; }

    /// <summary>Billing interval amount (e.g. 1 with <see cref="IntervalUnit"/> "month").</summary>
    public int? Interval { get; set; }

    /// <summary>Billing interval unit wire value ("day" or "month").</summary>
    public string? IntervalUnit { get; set; }
}