using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A purchasable plan from the configured Maxio product family.</summary>
public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? PricePointHandle { get; set; }
}

/// <summary>A Maxio subscription as seen by the eShopOnWeb user.</summary>
public class SubscriptionDto
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
}

/// <summary>The plans currently offered, with an explicit partial-result flag.</summary>
public class SubscriptionPlanList
{
    public IReadOnlyList<SubscriptionPlanDto> Plans { get; init; } = [];
    public bool Truncated { get; init; }
}
