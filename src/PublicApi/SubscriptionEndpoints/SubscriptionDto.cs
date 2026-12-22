using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string State { get; set; } = string.Empty;
    public long CustomerId { get; set; }
    public long PlanId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public string? CurrencyCode { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? NextBillingDate { get; set; }
}