namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? PricePointId { get; set; }
    public string? NextBillingDate { get; set; }
    public string? CurrentPeriodEndsAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>True when the response describes a subscription that already existed.</summary>
    public bool IsExisting { get; set; }
}
