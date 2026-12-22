using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>An available subscription plan (a product of the configured Maxio product family).</summary>
public class SubscriptionPlanDto
{
    public int? ProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public List<SubscriptionPlanPricePointDto> PricePoints { get; set; } = new();
}

/// <summary>One subscribable price point of a plan. Prices are in the product's currency cents.</summary>
public class SubscriptionPlanPricePointDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Type { get; set; }
}