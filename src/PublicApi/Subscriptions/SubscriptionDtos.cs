using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

/// <summary>Plans offered, and whether the list is complete (false when a page cap cut it short).</summary>
public record PlanCatalogResult(IReadOnlyList<PlanDto> Plans, bool IsComplete);

/// <summary>The authenticated eShopOnWeb user a subscription operation acts for.</summary>
public record SubscriptionCaller(string UserId, string UserName, string? Email);
