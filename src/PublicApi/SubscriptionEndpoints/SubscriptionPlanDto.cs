namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long? PriceInCents { get; set; }

    public decimal? Price { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public int? ProductPricePointId { get; set; }

    public string? ProductPricePointHandle { get; set; }

    public bool? RequireCreditCard { get; set; }

    public bool? Taxable { get; set; }
}
