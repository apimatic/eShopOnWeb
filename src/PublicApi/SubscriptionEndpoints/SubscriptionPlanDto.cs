namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }

    /// <summary>The plan renews every <see cref="Interval"/> <see cref="IntervalUnit"/>s.</summary>
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>True when the plan needs a payment method. None is collected, so it cannot be subscribed to here.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
