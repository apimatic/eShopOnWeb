using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeToPlanRequest
{
    public string? PlanHandle { get; set; }
}

public sealed class SubscriptionPlanResponse
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int? BillingInterval { get; set; }
    public string? BillingIntervalUnit { get; set; }
}

public sealed class SubscriptionResponse
{
    public long Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public int? BillingInterval { get; set; }
    public string? BillingIntervalUnit { get; set; }
}
