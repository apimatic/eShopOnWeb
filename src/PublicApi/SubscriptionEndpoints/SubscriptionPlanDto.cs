namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }

    /// <summary>
    /// The plan renews every <see cref="Interval"/> <see cref="IntervalUnit"/>s, e.g. every 1 month
    /// </summary>
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>
    /// Plans that require a payment method cannot be subscribed to through this API
    /// </summary>
    public bool RequiresPaymentMethod { get; set; }
}
