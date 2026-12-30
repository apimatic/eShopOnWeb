using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A plan a shopper can subscribe to.</summary>
public class SubscriptionPlanDto
{
    /// <summary>The plan's stable handle — pass it to subscribe or switch.</summary>
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? BillingInterval { get; set; }
    public string? BillingIntervalUnit { get; set; }

    public static SubscriptionPlanDto From(BillingPlan p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m,
        BillingInterval = p.Interval,
        BillingIntervalUnit = p.IntervalUnit,
    };
}
