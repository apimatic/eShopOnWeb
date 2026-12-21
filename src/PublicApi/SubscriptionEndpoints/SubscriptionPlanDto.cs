namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A plan available for subscription, projected from the configured Maxio product family.
/// </summary>
public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int BillingInterval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string BillingPeriod { get; set; } = string.Empty;
}
