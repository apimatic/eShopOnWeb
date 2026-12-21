namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionPlanDto
{
    /// <summary>Stable Maxio product handle; pass this to POST /api/subscriptions.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int PricePointId { get; set; }
    public string? PricePointHandle { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}
