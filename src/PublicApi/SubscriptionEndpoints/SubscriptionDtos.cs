using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>False when the page cap stopped the catalog walk before the end.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal Price { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>False when the page cap stopped the walk before the end.</summary>
    public bool IsComplete { get; set; } = true;
}

/// <summary>Body of subscribe / switch. The plan handle may arrive under any of these names.</summary>
public class PlanHandleRequest : BaseMessage
{
    public string? PlanHandle { get; set; }
    public string? NewPlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    [JsonIgnore]
    public string? Resolved =>
        new[] { PlanHandle, NewPlanHandle, ProductHandle, Handle }
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();
}
