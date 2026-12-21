namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan from the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public int PriceInCents { get; set; }

    public decimal Price { get; set; }

    public string? Currency { get; set; }

    public int Interval { get; set; }

    public string IntervalUnit { get; set; } = string.Empty;
}
