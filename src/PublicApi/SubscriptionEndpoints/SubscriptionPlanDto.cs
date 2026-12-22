namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// One subscribable plan offered by the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }

    /// <summary>The provider's billing-interval wire value ("month"/"day").</summary>
    public string? IntervalUnit { get; set; }

    public bool? RequireCreditCard { get; set; }
    public bool? Taxable { get; set; }
}