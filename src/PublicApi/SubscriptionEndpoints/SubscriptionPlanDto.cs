namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public string Price { get; set; } = "0.00";
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public long? InitialChargeInCents { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? ProductPricePointId { get; set; }
    public string? ProductPricePointHandle { get; set; }
}
