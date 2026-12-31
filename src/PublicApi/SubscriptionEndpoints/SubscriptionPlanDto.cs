namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing to it</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary>Amount charged every billing interval</summary>
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int BillingInterval { get; set; }
    /// <summary>"day" or "month"</summary>
    public string BillingIntervalUnit { get; set; } = string.Empty;
    public bool RequiresPaymentMethod { get; set; }
}
