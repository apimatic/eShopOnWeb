using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}
