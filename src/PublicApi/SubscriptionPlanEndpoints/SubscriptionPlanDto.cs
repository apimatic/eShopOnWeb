namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>A subscribable plan published by the billing provider.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    public decimal Price => PriceInCents / 100m;

    public int Interval { get; set; }

    public string IntervalUnit { get; set; } = string.Empty;

    public string? PricePointName { get; set; }
}
