namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Price per billing period, in the billing site's currency.</summary>
    public decimal? Price { get; set; }

    /// <summary>The plan bills every <c>Interval</c> <c>IntervalUnit</c>s, for example every 1 month.</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}
