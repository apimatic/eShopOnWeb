namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }

    /// <summary>The plan bills every Interval IntervalUnits, e.g. every 1 month.</summary>
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public decimal? SetupFee { get; set; }
    public decimal? TrialPrice { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}
