using System;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    /// <summary>Handle of the plan to move to (from GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListSubscriptionPlansResponse
{
    public System.Collections.Generic.List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the plan listing was cut short; the list may be incomplete.</summary>
    public bool IsTruncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = "";
    public bool IsActive { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }

    public static SubscriptionDto From(SubscriptionInfo s) => new()
    {
        SubscriptionId = s.SubscriptionId,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        State = s.State,
        IsActive = s.IsActive,
        NextBillingDate = s.NextBillingDate,
    };
}

public class ListSubscriptionsResponse
{
    public System.Collections.Generic.List<SubscriptionDto> Subscriptions { get; set; } = new();
}
