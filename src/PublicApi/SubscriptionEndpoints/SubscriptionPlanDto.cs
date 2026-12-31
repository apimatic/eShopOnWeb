namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; }
    public string Name { get; set; }
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; }
    public decimal? SetupFee { get; set; }
    public decimal? TrialPrice { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }

    /// <summary>Plans that require a payment method are listed, but cannot be subscribed to yet.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
