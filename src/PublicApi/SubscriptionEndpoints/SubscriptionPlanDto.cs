namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>
    /// Identifies the plan when subscribing
    /// </summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }

    /// <summary>
    /// The plan bills every Interval IntervalUnits, e.g. every 1 month
    /// </summary>
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>
    /// Plans that require a payment method are listed but cannot be subscribed to yet
    /// </summary>
    public bool RequiresPaymentMethod { get; set; }
}
