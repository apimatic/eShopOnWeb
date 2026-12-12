namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Stable plan identifier; send it as <c>planHandle</c> to subscribe.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary>Recurring price per billing interval, in the billing site's currency.</summary>
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    /// <summary>For example <c>month</c> or <c>day</c>.</summary>
    public string? IntervalUnit { get; set; }
}
