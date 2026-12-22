namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered for purchase.
/// </summary>
public class SubscriptionPlanDto
{
    public int? Id { get; set; }

    /// <summary>Stable plan handle — the identifier POST /api/subscriptions accepts.</summary>
    public string? Handle { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    public long? PriceInCents { get; set; }

    /// <summary>Recurring price in whole currency units (PriceInCents / 100).</summary>
    public decimal? Price { get; set; }

    public int? Interval { get; set; }

    /// <summary>Billing interval unit wire value ("day" or "month").</summary>
    public string? IntervalUnit { get; set; }
}