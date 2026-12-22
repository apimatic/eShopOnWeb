namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string? CurrencyCode { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int IntervalCount { get; set; }
    public int? TrialPeriodDays { get; set; }
    public string? ProductFamilyHandle { get; set; }
}