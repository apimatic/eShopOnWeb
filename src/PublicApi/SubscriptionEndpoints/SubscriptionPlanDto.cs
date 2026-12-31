namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }

    /// <summary>Length of the billing period, counted in <see cref="IntervalUnit"/>.</summary>
    public int? Interval { get; set; }

    /// <summary><c>month</c> or <c>day</c>.</summary>
    public string? IntervalUnit { get; set; }
}
