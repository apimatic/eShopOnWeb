using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class PlanListResponse : BaseResponse
{
    public PlanListResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the walk of the family's products stopped at the page cap.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionResponseDto : BaseResponse
{
    public SubscriptionResponseDto(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class SubscriptionListResponse : BaseResponse
{
    public SubscriptionListResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>Body for subscribe / switch. The plan handle is accepted under a few common names.</summary>
public class PlanHandleBody
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? ProductHandle { get; set; }
    public string? NewPlanHandle { get; set; }
    [JsonPropertyName("plan_handle")] public string? PlanHandleSnake { get; set; }
    [JsonPropertyName("product_handle")] public string? ProductHandleSnake { get; set; }
    [JsonPropertyName("new_plan_handle")] public string? NewPlanHandleSnake { get; set; }

    public string? Resolve()
    {
        foreach (var v in new[] { PlanHandle, NewPlanHandle, Handle, ProductHandle, PlanHandleSnake, NewPlanHandleSnake, ProductHandleSnake })
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return null;
    }
}
