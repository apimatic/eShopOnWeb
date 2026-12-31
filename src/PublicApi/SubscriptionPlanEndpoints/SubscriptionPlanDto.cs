namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing to it</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public decimal? SetupFee { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public decimal? TrialPrice { get; set; }

    /// <summary>Plans that require a payment method cannot be subscribed to through this API</summary>
    public bool RequiresPaymentMethod { get; set; }
}
