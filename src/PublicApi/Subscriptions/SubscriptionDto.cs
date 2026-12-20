using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public long ProductPriceInCents { get; set; }
    public decimal Price { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public string Reference { get; set; } = string.Empty;
}
