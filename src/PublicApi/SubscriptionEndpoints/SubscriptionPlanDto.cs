namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }

    /// <summary>The plan renews every <see cref="BillingInterval"/> <see cref="BillingIntervalUnit"/>s, e.g. 1 month.</summary>
    public int BillingInterval { get; set; }
    public string BillingIntervalUnit { get; set; } = string.Empty;

    /// <summary>Plans that require a payment method cannot be subscribed to through this API.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
