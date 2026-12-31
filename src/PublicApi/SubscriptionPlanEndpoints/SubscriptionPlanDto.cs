namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Pass this as planHandle to subscribe</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public decimal? SetupFee { get; set; }
    public PlanTrialDto? Trial { get; set; }
    /// <summary>Plans that require a payment method cannot be subscribed to through this API yet</summary>
    public bool RequiresPaymentMethod { get; set; }
}

public class PlanTrialDto
{
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
}
