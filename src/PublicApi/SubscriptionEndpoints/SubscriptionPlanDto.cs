namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }

    /// <summary>The plan renews every <c>Interval</c> <c>IntervalUnit</c>s, for example every 1 month.</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>Plans that require a payment method cannot be subscribed to through this API.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
