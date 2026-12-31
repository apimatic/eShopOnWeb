namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public string Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; }

    /// <summary>Plans that need a payment method cannot be subscribed to through this API.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
