namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public string? Currency { get; set; }
    /// <summary>The plan is billed every Interval IntervalUnits, e.g. every 1 month</summary>
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? SetupFeeInCents { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    /// <summary>Plans that require a payment method can't be subscribed to through this API</summary>
    public bool RequiresPaymentMethod { get; set; }
}
