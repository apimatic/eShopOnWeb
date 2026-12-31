namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    /// <summary>Number of <see cref="IntervalUnit"/>s between charges.</summary>
    public int Interval { get; set; }
    /// <summary>"day" or "month".</summary>
    public string IntervalUnit { get; set; } = string.Empty;
    public decimal? SetupFee { get; set; }
    public PlanTrialDto? Trial { get; set; }
    /// <summary>Plans that require a payment method are listed but cannot be subscribed to through this API.</summary>
    public bool RequiresPaymentMethod { get; set; }
}

public class PlanTrialDto
{
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
}
