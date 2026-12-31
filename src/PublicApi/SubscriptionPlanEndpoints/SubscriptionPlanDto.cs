namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
    public string? Currency { get; set; }

    /// <summary>Together with <see cref="IntervalUnit"/>, how often the price is billed: 1 month.</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>True for a plan that cannot be subscribed to here, because no payment method is collected.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
