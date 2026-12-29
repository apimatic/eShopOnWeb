using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListSubscriptionPlansResponse
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>False when the walk over Maxio's pages was cut short by the page cap.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class ListMySubscriptionsResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}

public class SubscribeRequest
{
    /// <summary>Handle of the plan, e.g. one returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    /// <summary>Handle of the new plan.</summary>
    public string? PlanHandle { get; set; }
}
