namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Identifies the plan when subscribing.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary>Amount billed every interval, in whole currency units.</summary>
    public decimal Price { get; set; }
    /// <summary>ISO 4217 code.</summary>
    public string? Currency { get; set; }
    /// <summary>Billing frequency together with <see cref="IntervalUnit"/>, e.g. every 1 month.</summary>
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
}
