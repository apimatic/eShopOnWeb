namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }

    /// <summary>Billing interval, e.g. 1 with <see cref="IntervalUnit"/> "month".</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>True when the plan needs a payment method, which this storefront does not collect yet.</summary>
    public bool RequiresPaymentMethod { get; set; }
}
