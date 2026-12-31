namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary>In whole currency units, per billing period.</summary>
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    /// <summary>Length of the billing period, in units of <see cref="IntervalUnit"/>.</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}
