namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan: a Maxio product inside the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }

    /// <summary>Billing interval unit wire value (e.g. "month", "day").</summary>
    public string? IntervalUnit { get; set; }
}